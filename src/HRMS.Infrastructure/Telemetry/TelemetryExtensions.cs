using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace HRMS.Infrastructure.Telemetry;

public static class TelemetryExtensions
{
    public const string SourceName = "SparklingGlam.HRMS";
    public static readonly ActivitySource Activities = new(SourceName);
    public static readonly Meter Meter = new(SourceName);

    public static IServiceCollection AddHrmsTelemetry(this IServiceCollection services, IConfiguration configuration, string serviceName)
    {
        var enabled = !string.IsNullOrWhiteSpace(configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing =>
            {
                tracing.AddSource(SourceName).AddAspNetCoreInstrumentation(options => options.RecordException = false);
                if (enabled)
                {
                    tracing.AddOtlpExporter();
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(SourceName).AddAspNetCoreInstrumentation();
                if (enabled)
                {
                    metrics.AddOtlpExporter();
                }
            });
        return services;
    }
}
