namespace HRMS.Api.Features.Authentication.RequestOtp;

public sealed record RequestOtpRequest(string? Email);
public static class RequestOtpEndpoint
{
    public static void MapRequestOtp(this RouteGroupBuilder group) => group.MapPost("/request-otp", async (RequestOtpRequest request, HttpContext context, AuthService service, CancellationToken ct) =>
    {
        if (AuthService.NormalizeEmail(request.Email) is null)
            return AuthHttp.Problem("invalid_email", 400, "Enter a valid work email address.");
        var browser = AuthHttp.BrowserContext(context);
        if (browser is null) return AuthHttp.Problem("invalid_challenge", 400, "Reload the sign-in page and try again.");
        return AuthHttp.OtpResult(context, await service.RequestAsync(request.Email!, browser, context.TraceIdentifier, ct));
    }).RequireRateLimiting("otp-request").WithName("RequestOtp");
}

