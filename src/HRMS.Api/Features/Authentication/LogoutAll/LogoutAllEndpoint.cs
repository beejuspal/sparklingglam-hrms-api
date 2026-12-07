namespace HRMS.Api.Features.Authentication.LogoutAll;

public static class LogoutAllEndpoint
{
    public static void MapLogoutAll(this RouteGroupBuilder group) => group.MapPost("/logout-all", async (HttpContext context, AuthService service, CancellationToken ct) =>
    {
        await service.LogoutAllAsync(AuthHttp.UserId(context.User), context.TraceIdentifier, ct);
        AuthHttp.ClearCookies(context);
        return TypedResults.NoContent();
    }).RequireAuthorization().RequireRateLimiting("auth-session").WithName("LogoutAll");
}

