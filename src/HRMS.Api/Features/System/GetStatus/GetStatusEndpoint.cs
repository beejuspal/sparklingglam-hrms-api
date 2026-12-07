using System.Reflection;

namespace HRMS.Api.Features.System.GetStatus;

public static class GetStatusEndpoint
{
    /// <summary>App version from the build (Directory.Build.props), without any source-control suffix.</summary>
    public static readonly string Version =
        (typeof(GetStatusEndpoint).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    public static IEndpointRouteBuilder MapGetStatus(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/system/status", () => TypedResults.Ok(
            new StatusResponse("SparklingGlam HRMS API", Version, "email-otp")))
            .WithName("GetSystemStatus")
            .WithTags("System");
        return endpoints;
    }
}

public sealed record StatusResponse(string Name, string Version, string Authentication);
