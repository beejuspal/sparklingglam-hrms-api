namespace HRMS.Api.Features.Authentication.Logout;

public static class LogoutEndpoint
{
    public static void MapLogout(this RouteGroupBuilder group) => group.MapPost("/logout", async (HttpContext context, AuthService service, CancellationToken ct) =>
    {
        var refresh = context.Request.Cookies[AuthHttp.RefreshCookie];
        if (refresh?.Length <= 256) await service.LogoutAsync(refresh, context.TraceIdentifier, ct);
        else if (context.User.Identity?.IsAuthenticated == true)
            await service.RevokeSessionAsync(AuthHttp.UserId(context.User), AuthHttp.SessionId(context.User), context.TraceIdentifier, ct);
        AuthHttp.ClearCookies(context);
        return TypedResults.NoContent();
    }).RequireRateLimiting("auth-session").WithName("Logout");
}

