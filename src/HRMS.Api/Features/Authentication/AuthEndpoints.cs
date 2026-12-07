using HRMS.Api.Features.Authentication.Activity;
using HRMS.Api.Features.Authentication.GetCsrf;
using HRMS.Api.Features.Authentication.GetMe;
using HRMS.Api.Features.Authentication.GetSessions;
using HRMS.Api.Features.Authentication.Logout;
using HRMS.Api.Features.Authentication.LogoutAll;
using HRMS.Api.Features.Authentication.Refresh;
using HRMS.Api.Features.Authentication.RequestOtp;
using HRMS.Api.Features.Authentication.ResendOtp;
using HRMS.Api.Features.Authentication.RevokeSession;
using HRMS.Api.Features.Authentication.VerifyOtp;

namespace HRMS.Api.Features.Authentication;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapPasswordlessAuthentication(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth").WithTags("Authentication").AddEndpointFilter<AuthRequestFilter>();
        group.MapGetCsrf(); group.MapRequestOtp(); group.MapResendOtp(); group.MapVerifyOtp();
        group.MapRefresh(); group.MapLogout(); group.MapLogoutAll(); group.MapGetMe();
        group.MapGetSessions(); group.MapRevokeSession(); group.MapActivity();
        return endpoints;
    }
}

