namespace HRMS.Api.Features.System.GetStatus;

public static class GetStatusEndpoint
{
    public static IEndpointRouteBuilder MapGetStatus(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/system/status", () => TypedResults.Ok(
            new StatusResponse("SparklingGlam HRMS API", 9, "email-otp")))
            .WithName("GetSystemStatus")
            .WithTags("System");
        return endpoints;
    }
}

public sealed record StatusResponse(string Name, int Phase, string Authentication);
