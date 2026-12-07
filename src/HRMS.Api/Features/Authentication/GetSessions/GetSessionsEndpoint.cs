namespace HRMS.Api.Features.Authentication.GetSessions;

public static class GetSessionsEndpoint
{
    public static void MapGetSessions(this RouteGroupBuilder group) => group.MapGet("/sessions", async (HttpContext context, AuthService service, CancellationToken ct) =>
        TypedResults.Ok(new { items = await service.SessionsAsync(AuthHttp.UserId(context.User), AuthHttp.SessionId(context.User), ct) }))
        .RequireAuthorization().WithName("GetSessions");
}

