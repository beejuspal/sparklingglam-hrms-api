using System.Globalization;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Audit;

public sealed record AuditEntry(DateTime AtUtc, string Source, string Action, string? Actor, string? Outcome);
public sealed record AuditPage(AuditEntry[] Items, int Total, int Page, int PageSize);

/// <summary>Read-only activity log for SuperAdmins: who did what, across people, calendar, leave, attendance corrections, payroll and sign-in. It holds no pay amounts, reasons or other details.</summary>
public sealed class AuditService(SqlConnectionFactory connections, IOptions<AuthOptions> options)
{
    private static readonly string[] Sources = ["People", "Scheduling", "Leave", "Corrections", "Payroll", "Sign-in"];
    private const string Union = """
        SELECT a.CreatedAtUtc AtUtc,'People' Source,a.Action,a.ActorUserId Actor,CAST(NULL AS varchar(40)) Outcome FROM people.ChangeAuditLogs a WHERE a.OrganizationId=@Org
        UNION ALL SELECT a.CreatedAtUtc,'Scheduling',a.Action,a.ActorUserId,NULL FROM scheduling.ChangeAuditLogs a WHERE a.OrganizationId=@Org
        UNION ALL SELECT a.CreatedAtUtc,'Leave',a.Action,a.ActorUserId,NULL FROM [leave].SimpleHistory a WHERE a.OrganizationId=@Org
        UNION ALL SELECT a.CreatedAtUtc,'Corrections',a.Action,a.ActorUserId,NULL FROM attendance.CorrectionHistory a WHERE a.OrganizationId=@Org
        UNION ALL SELECT a.CreatedAtUtc,'Payroll',a.Action,a.ActorUserId,NULL FROM payroll.RunHistory a WHERE a.OrganizationId=@Org
        UNION ALL SELECT a.CreatedAtUtc,'Sign-in',a.Action,a.UserId,a.Outcome FROM auth.AuthenticationAuditLogs a WHERE a.OrganizationId=@Org
        """;

    public async Task<AuditPage> ListAsync(MeResponse me, string? source, string? from, string? to, int page, CancellationToken ct)
    {
        if (!me.Permissions.Contains("users.manage", StringComparer.Ordinal)) throw new PeopleFailure("forbidden", 403, "You do not have permission to view the activity log.");
        if (page is < 1 or > 100000 || (source is not null && !Sources.Contains(source))) throw PeopleFailure.Invalid();
        const int size = 50;
        var org = options.Value.OrganizationId;
        await using var c = await connections.OpenAsync(ct);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(await c.QuerySingleAsync<string>(new CommandDefinition("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org = org }, cancellationToken: ct)));
        DateTime? start = from is null ? null : Local(from, zone, 0), end = to is null ? null : Local(to, zone, 1);
        var args = new { Org = org, Source = source, Start = start, End = end, Skip = (page - 1) * size, Size = size };
        var filter = "WHERE (@Source IS NULL OR u.Source=@Source) AND (@Start IS NULL OR u.AtUtc>=@Start) AND (@End IS NULL OR u.AtUtc<@End)";
        var total = await c.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT COUNT(*) FROM ({Union}) u {filter};", args, commandTimeout: 15, cancellationToken: ct));
        var rows = await c.QueryAsync<Row>(new CommandDefinition($"""
            SELECT u.AtUtc,u.Source,u.Action,usr.DisplayName Actor,u.Outcome FROM ({Union}) u
            LEFT JOIN auth.Users usr ON usr.OrganizationId=@Org AND usr.Id=u.Actor {filter}
            ORDER BY u.AtUtc DESC,u.Source,u.Action OFFSET @Skip ROWS FETCH NEXT @Size ROWS ONLY;
            """, args, commandTimeout: 15, cancellationToken: ct));
        return new(rows.Select(r => new AuditEntry(DateTime.SpecifyKind(r.AtUtc, DateTimeKind.Utc), r.Source, r.Action, r.Actor, r.Outcome)).ToArray(), total, page, size);
    }

    /// <summary>Start of a local calendar day (plus offset days) as a UTC time.</summary>
    private static DateTime Local(string value, TimeZoneInfo zone, int addDays)
        => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && day.Year is >= 2000 and <= 2100
            ? TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(day.AddDays(addDays), DateTimeKind.Unspecified), zone) : throw PeopleFailure.Invalid();

    private sealed class Row { public DateTime AtUtc { get; set; } public string Source { get; set; } = ""; public string Action { get; set; } = ""; public string? Actor { get; set; } public string? Outcome { get; set; } }
}

public static class AuditEndpoints
{
    public static IServiceCollection AddAudit(this IServiceCollection services) => services.AddScoped<AuditService>();

    public static IEndpointRouteBuilder MapAudit(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/audit").WithTags("Audit").RequireAuthorization().AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<AuditFailureFilter>();
        group.MapGet("", async (string? source, string? from, string? to, int? page, HttpContext c, AuditService s, CancellationToken ct) =>
        {
            c.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(await s.ListAsync((MeResponse)c.Items[AuthHttp.MeKey]!, source, from, to, page ?? 1, ct));
        });
        return endpoints;
    }
}

public sealed class AuditFailureFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (PeopleFailure error) { return AuthHttp.Problem(error.Code, error.Status, error.Message); }
    }
}
