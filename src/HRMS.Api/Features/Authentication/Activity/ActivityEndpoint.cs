namespace HRMS.Api.Features.Authentication.Activity;

public static class ActivityEndpoint
{
    public static void MapActivity(this RouteGroupBuilder group) => group.MapPost("/activity", async (HttpContext context, AuthService service, CancellationToken ct) =>
    {
        var accepted = await service.ActivityAsync(AuthHttp.UserId(context.User), AuthHttp.SessionId(context.User), AuthHttp.SecurityVersion(context.User), ct);
        return accepted ? (IResult)TypedResults.NoContent() : AuthHttp.Problem("unauthenticated", 401, "Your session has expired or is unavailable.");
    }).RequireAuthorization().RequireRateLimiting("auth-session").WithName("RecordUserActivity");
}

