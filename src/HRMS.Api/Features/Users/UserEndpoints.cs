using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;

namespace HRMS.Api.Features.Users;

public static class UserEndpoints
{
    public static IServiceCollection AddUsers(this IServiceCollection services) => services.AddScoped<UserService>();

    public static IEndpointRouteBuilder MapUsers(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/users").WithTags("Users").RequireAuthorization().AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<UserFailureFilter>();
        group.MapGet("", async (HttpContext c, UserService s, CancellationToken ct) => Results.Ok(new { Items = await s.ListAsync(Me(c), ct) }));
        group.MapPost("", async (UserCreateInput input, HttpContext c, UserService s, CancellationToken ct) => Results.Ok(await s.CreateAsync(Me(c), input, ct)));
        group.MapPost("/{id:guid}/roles", async (Guid id, UserRolesInput input, HttpContext c, UserService s, CancellationToken ct) => Results.Ok(await s.ChangeRolesAsync(Me(c), id, input, ct)));
        group.MapPost("/{id:guid}/status", async (Guid id, UserStatusInput input, HttpContext c, UserService s, CancellationToken ct) => Results.Ok(await s.ChangeStatusAsync(Me(c), id, input, ct)));
        return endpoints;
    }

    private static MeResponse Me(HttpContext c) => (MeResponse)c.Items[AuthHttp.MeKey]!;
}

public sealed class UserFailureFilter(ILogger<UserFailureFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (PeopleFailure error) { return AuthHttp.Problem(error.Code, error.Status, error.Message); }
        catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number is 2601 or 2627 or 547 or 1205)
        { logger.LogWarning("User account write conflict with SQL category {SqlErrorNumber}", error.Number); return AuthHttp.Problem("user_conflict", 409, "This account changed or conflicts with another. Reload and try again."); }
    }
}
