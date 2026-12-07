namespace HRMS.Api.Features.Authentication.GetMe;

public static class GetMeEndpoint
{
    public static void MapGetMe(this RouteGroupBuilder group) => group.MapGet("/me", (HttpContext context) =>
        TypedResults.Ok((MeResponse)context.Items[AuthHttp.MeKey]!)).RequireAuthorization().WithName("GetMe");
}

