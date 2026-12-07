using HRMS.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Authentication.VerifyOtp;

public sealed record VerifyOtpRequest(Guid ChallengeId, string? Otp);
public static class VerifyOtpEndpoint
{
    public static void MapVerifyOtp(this RouteGroupBuilder group) => group.MapPost("/verify-otp", async (VerifyOtpRequest request, HttpContext context, AuthService service, IOptions<AuthOptions> options, TimeProvider clock, CancellationToken ct) =>
    {
        var browser = AuthHttp.BrowserContext(context);
        if (browser is null || request.ChallengeId == Guid.Empty || request.Otp is null || request.Otp.Length != 6 || request.Otp.Any(character => character is < '0' or > '9'))
            return AuthHttp.Problem("invalid_challenge", 400, "The code or challenge is invalid or expired.");
        var outcome = await service.VerifyAsync(request.ChallengeId, request.Otp, browser, context.Request.Headers.UserAgent.ToString(), context.TraceIdentifier, ct);
        if (outcome.Failure == AuthFailure.Throttled)
        {
            context.Response.Headers.RetryAfter = "60";
            return AuthHttp.Problem("auth_rate_limited", 429, "Please wait before trying again.");
        }
        if (outcome.User is null) return AuthHttp.Problem("invalid_challenge", 400, "The code or challenge is invalid or expired.");
        AuthHttp.SetCookies(context, outcome, options.Value, clock);
        return (IResult)TypedResults.Ok(new VerifyResponse(outcome.User, outcome.User.Permissions));
    }).RequireRateLimiting("otp-verify").WithName("VerifyOtp");
}

