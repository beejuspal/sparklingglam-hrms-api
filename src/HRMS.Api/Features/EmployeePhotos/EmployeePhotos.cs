using System.Data.Common;
using System.Security.Cryptography;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.EmployeePhotos;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.EmployeePhotos;

public sealed record PhotoInput(string ContentType, string ImageBase64, string Version);
public sealed record RemovePhotoInput(string Version);
public sealed record PhotoChanged(Guid Id, string Version);

public static class EmployeePhotoEndpoints
{
    public static IServiceCollection AddEmployeePhotos(this IServiceCollection services) => services.AddScoped<EmployeePhotoService>();

    public static IEndpointRouteBuilder MapEmployeePhotos(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/people/employees").WithTags("Employee photos").RequireAuthorization()
            .AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PhotoFailureFilter>();
        group.MapGet("/{id:guid}/photo", async (Guid id, HttpContext context, EmployeePhotoService service, CancellationToken ct) =>
        {
            var photo = await service.ReadAsync(id, (MeResponse)context.Items[AuthHttp.MeKey]!, ct);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.Pragma = "no-cache";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.File(photo, "image/png", enableRangeProcessing: false);
        });
        group.MapPost("/{id:guid}/photo", async (Guid id, PhotoInput input, HttpContext context, EmployeePhotoService service, CancellationToken ct) =>
            Results.Ok(await service.SaveAsync(id, input, AuthHttp.UserId(context.User), ct)))
            .RequireAuthorization("permission:employees.update");
        group.MapPost("/{id:guid}/photo/remove", async (Guid id, RemovePhotoInput input, HttpContext context, EmployeePhotoService service, CancellationToken ct) =>
            Results.Ok(await service.ChangeAsync(id, input.Version, null, AuthHttp.UserId(context.User), ct)))
            .RequireAuthorization("permission:employees.update");
        return endpoints;
    }
}

public sealed class EmployeePhotoService(SqlConnectionFactory connections, IOptions<AuthOptions> options)
{
    private Guid Organization => options.Value.OrganizationId;
    private static CommandDefinition Command(string sql, object? parameters, DbTransaction? tx, CancellationToken ct) => new(sql, parameters, tx, commandTimeout: 10, cancellationToken: ct);

    public async Task<byte[]> ReadAsync(Guid id, MeResponse actor, CancellationToken ct)
    {
        if (!actor.Permissions.Contains("employees.read") && !(actor.EmployeeId == id && actor.Permissions.Contains("employees.read.own"))) throw PeopleFailure.Missing();
        await using var connection = await connections.OpenAsync(ct);
        return await connection.QuerySingleOrDefaultAsync<byte[]>(Command("""
            SELECT f.Content FROM people.Employees e JOIN files.FileObjects f ON f.OrganizationId=e.OrganizationId AND f.Id=e.PhotoFileObjectId
            WHERE e.OrganizationId=@Organization AND e.Id=@Id;
            """, new { Organization, Id = id }, null, ct)) ?? throw PeopleFailure.Missing();
    }

    public Task<PhotoChanged> SaveAsync(Guid id, PhotoInput input, Guid actor, CancellationToken ct)
    {
        if (input.ContentType != "image/png" || string.IsNullOrWhiteSpace(input.ImageBase64) || input.ImageBase64.Length > (PngPhoto.MaxBytes + 2) / 3 * 4) throw PeopleFailure.Invalid();
        byte[] decoded;
        try { decoded = Convert.FromBase64String(input.ImageBase64); }
        catch (FormatException) { throw PeopleFailure.Invalid(); }
        var normalized = PngPhoto.Normalize(decoded) ?? throw PeopleFailure.Invalid();
        return ChangeAsync(id, input.Version, normalized, actor, ct);
    }

    public async Task<PhotoChanged> ChangeAsync(Guid id, string version, byte[]? photo, Guid actor, CancellationToken ct)
    {
        var expected = new byte[8];
        if (version is null || !Convert.TryFromBase64String(version, expected, out var length) || length != 8) throw PeopleFailure.Invalid();
        await using var connection = await connections.OpenAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var gate = await connection.ExecuteScalarAsync<int>(Command("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", new { Resource = $"people:{Organization:N}" }, tx, ct));
        if (gate < 0) throw PeopleFailure.Conflict("Another organization update is in progress. Try again.");
        var actual = await connection.QuerySingleOrDefaultAsync<byte[]>(Command("SELECT Version FROM people.Employees WITH(UPDLOCK) WHERE OrganizationId=@Organization AND Id=@Id;", new { Organization, Id = id }, tx, ct));
        if (actual is null) throw PeopleFailure.Missing();
        if (!actual.AsSpan().SequenceEqual(expected)) throw PeopleFailure.Stale();
        var privileged = await connection.ExecuteScalarAsync<int>(Command("""
            SELECT COUNT(*) FROM people.Employees e JOIN auth.Users u ON u.OrganizationId=e.OrganizationId AND u.Id=e.UserId
            WHERE e.OrganizationId=@Organization AND e.Id=@Id AND (u.AccountKind<>'Employee' OR EXISTS(
                SELECT 1 FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId
                WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND (r.Code IN ('SuperAdmin','AdminHR') OR EXISTS(
                    SELECT 1 FROM auth.RolePermissions rp JOIN auth.Permissions p ON p.Id=rp.PermissionId
                    WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND p.Code='auth.permissions.manage'))));
            """, new { Organization, Id = id }, tx, ct));
        if (privileged != 0) throw new PeopleFailure("privileged_identity", 403, "A privileged administrator identity requires a separate operator process.");
        Guid? file = photo is null ? null : Guid.NewGuid();
        if (photo is not null)
            await connection.ExecuteAsync(Command("""
                INSERT files.FileObjects(Id,OrganizationId,ContentType,SizeBytes,ContentHash,Content,CreatedByUserId)
                VALUES(@File,@Organization,'image/png',@Size,@Hash,@Content,@Actor);
                """, new { File = file, Organization, Size = photo.Length, Hash = SHA256.HashData(photo), Content = photo, Actor = actor }, tx, ct));
        var updated = await connection.QuerySingleAsync<byte[]>(Command("""
            UPDATE people.Employees SET PhotoFileObjectId=@File,UpdatedAtUtc=SYSUTCDATETIME() OUTPUT inserted.Version WHERE OrganizationId=@Organization AND Id=@Id;
            INSERT people.ChangeAuditLogs(Id,OrganizationId,ActorUserId,EntityId,Action) VALUES(NEWID(),@Organization,@Actor,@Id,@Action);
            """, new { File = file, Organization, Id = id, Actor = actor, Action = photo is null ? "EmployeePhotoRemoved" : "EmployeePhotoChanged" }, tx, ct));
        await tx.CommitAsync(ct);
        return new(id, Convert.ToBase64String(updated));
    }
}

public sealed class PhotoFailureFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (PeopleFailure failure) { return AuthHttp.Problem(failure.Code, failure.Status, failure.Message); }
    }
}
