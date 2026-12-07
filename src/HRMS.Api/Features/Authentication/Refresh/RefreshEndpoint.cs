using HRMS.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Authentication.Refresh;

public static class RefreshEndpoint
{
    public static void MapRefresh(this RouteGroupBuilder group) => group.MapPost("/refresh", async (HttpContext context, AuthService service, IOptions<AuthOptions> options, TimeProvider clock, CancellationToken ct) =>
    {
        if (!context.Request.Cookies.TryGetValue(AuthHttp.RefreshCookie, out var value) || value.Length is < 32 or > 256)
        { AuthHttp.ClearCookies(context); return AuthHttp.Problem("unauthenticated", 401, "Your session has expired or is unavailable."); }
        var outcome = await service.RefreshAsync(value, context.TraceIdentifier, ct);
        if (outcome.User is null)
        { AuthHttp.ClearCookies(context); return AuthHttp.Problem("unauthenticated", 401, "Your session has expired or is unavailable."); }
        AuthHttp.SetCookies(context, outcome, options.Value, clock);
        return (IResult)TypedResults.NoContent();
    }).RequireRateLimiting("auth-session").WithName("RefreshSession");
}

