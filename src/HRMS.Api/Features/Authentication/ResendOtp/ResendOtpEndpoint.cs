namespace HRMS.Api.Features.Authentication.ResendOtp;

public sealed record ResendOtpRequest(Guid ChallengeId);
public static class ResendOtpEndpoint
{
    public static void MapResendOtp(this RouteGroupBuilder group) => group.MapPost("/resend-otp", async (ResendOtpRequest request, HttpContext context, AuthService service, CancellationToken ct) =>
    {
        var browser = AuthHttp.BrowserContext(context);
        if (request.ChallengeId == Guid.Empty || browser is null) return AuthHttp.Problem("invalid_challenge", 400, "The code or challenge is invalid or expired.");
        return AuthHttp.OtpResult(context, await service.ResendAsync(request.ChallengeId, browser, context.TraceIdentifier, ct));
    }).RequireRateLimiting("otp-request").WithName("ResendOtp");
}

