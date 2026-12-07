using Microsoft.Extensions.Configuration;

namespace HRMS.Infrastructure.Authentication;

public static class LocalSettings
{
    public static void AddLocalSettings(this IConfigurationBuilder configuration, string[] args)
    {
        // Default hosts load appsettings.json and Development User Secrets. Never load
        // a credential-bearing workspace JSON file; operator environment overrides remain last.
        configuration.AddEnvironmentVariables();
        if (args.Length > 0) configuration.AddCommandLine(args);
    }
}
