using HRMS.Infrastructure.Authentication;
using Microsoft.AspNetCore.Antiforgery;

namespace HRMS.Api.Features.Authentication.GetCsrf;

public static class GetCsrfEndpoint
{
    public static void MapGetCsrf(this RouteGroupBuilder group) => group.MapGet("/csrf", (HttpContext context, IAntiforgery antiforgery, TimeProvider clock) =>
    {
        if (AuthHttp.BrowserContext(context) is null)
            context.Response.Cookies.Append(AuthHttp.ContextCookie, AuthCrypto.NewSecret(), AuthHttp.Cookie(clock.GetUtcNow().AddMinutes(15)));
        var tokens = antiforgery.GetAndStoreTokens(context);
        return TypedResults.Ok(new { requestToken = tokens.RequestToken });
    }).WithName("GetCsrf");
}

