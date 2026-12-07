namespace HRMS.Api.Features.Authentication.RevokeSession;

public static class RevokeSessionEndpoint
{
    public static void MapRevokeSession(this RouteGroupBuilder group) => group.MapDelete("/sessions/{id:guid}", async (Guid id, HttpContext context, AuthService service, CancellationToken ct) =>
    {
        if (!await service.RevokeSessionAsync(AuthHttp.UserId(context.User), id, context.TraceIdentifier, ct))
            return AuthHttp.Problem("not_found", 404, "The session was not found.");
        if (id == AuthHttp.SessionId(context.User)) AuthHttp.ClearCookies(context);
        return (IResult)TypedResults.NoContent();
    }).RequireAuthorization().RequireRateLimiting("auth-session").WithName("RevokeSession");
}

