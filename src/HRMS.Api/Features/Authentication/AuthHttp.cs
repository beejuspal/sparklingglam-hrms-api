using System.Globalization;
using System.Security.Claims;
using HRMS.Infrastructure.Authentication;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Authentication;

public static class AuthHttp
{
    public const string AccessCookie = "__Host-hrms-access";
    public const string RefreshCookie = "__Host-hrms-refresh";
    public const string ContextCookie = "__Host-hrms-preauth";
    public const string CsrfHeader = "X-CSRF-TOKEN";
    public const string MeKey = "hrms.current-user";

    public static CookieOptions Cookie(DateTimeOffset? expires = null) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        IsEssential = true,
        Expires = expires
    };

    public static IResult Problem(string code, int status, string title) => TypedResults.Problem(statusCode: status, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = code });

    public static string? BrowserContext(HttpContext context) => context.Request.Cookies.TryGetValue(ContextCookie, out var value) && value.Length is >= 32 and <= 128 ? value : null;
    public static Guid UserId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);
    public static Guid SessionId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sid")!);
    public static long SecurityVersion(ClaimsPrincipal user) => long.Parse(user.FindFirstValue("sv")!, CultureInfo.InvariantCulture);

    public static void SetCookies(HttpContext context, LoginOutcome outcome, AuthOptions settings, TimeProvider clock)
    {
        var absolute = new DateTimeOffset(outcome.User!.Session.AbsoluteExpiresAtUtc);
        var accessExpiry = clock.GetUtcNow().AddMinutes(settings.AccessTokenMinutes);
        if (accessExpiry > absolute) accessExpiry = absolute;
        context.Response.Cookies.Append(AccessCookie, outcome.AccessToken!, Cookie(accessExpiry));
        context.Response.Cookies.Append(RefreshCookie, outcome.RefreshToken!, Cookie(absolute));
    }

    public static void ClearCookies(HttpContext context)
    {
        context.Response.Cookies.Delete(AccessCookie, Cookie());
        context.Response.Cookies.Delete(RefreshCookie, Cookie());
    }

    public static IResult OtpResult(HttpContext context, OtpOutcome outcome)
    {
        if (outcome.Failure == AuthFailure.Throttled)
        {
            context.Response.Headers.RetryAfter = "60";
            return Problem("auth_rate_limited", 429, "Please wait before trying again.");
        }
        return outcome.Response is not null ? TypedResults.Accepted((string?)null, outcome.Response) : Problem("invalid_challenge", 400, "The code or challenge is invalid or expired.");
    }
}

public sealed class AuthRequestFilter(IOptions<AuthOptions> options, IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        if (!context.Request.IsHttps) return AuthHttp.Problem("https_required", 400, "HTTPS is required.");
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            var origin = context.Request.Headers.Origin;
            if (origin.Count != 1 || !options.Value.AllowedOrigins.Select(value => value.TrimEnd('/')).Contains(origin.ToString().TrimEnd('/'), StringComparer.OrdinalIgnoreCase))
                return AuthHttp.Problem("invalid_origin", 403, "The request origin is not allowed.");
            try { await antiforgery.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return AuthHttp.Problem("csrf_failed", 403, "The request could not be validated. Reload and try again."); }
        }
        return await next(invocation);
    }
}
