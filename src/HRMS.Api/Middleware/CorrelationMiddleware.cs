using System.Diagnostics.Metrics;
using HRMS.Infrastructure.Telemetry;
using Serilog.Context;

namespace HRMS.Api.Middleware;

public sealed class CorrelationMiddleware(RequestDelegate next)
{
    private static readonly Counter<long> Requests = TelemetryExtensions.Meter.CreateCounter<long>("hrms.http.requests");

    public async Task InvokeAsync(HttpContext context)
    {
        // Server-created IDs avoid reflecting attacker-controlled header content into logs.
        var correlationId = Guid.NewGuid().ToString("N");
        context.TraceIdentifier = correlationId;
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Correlation-ID"] = correlationId;
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.XFrameOptions = "DENY";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
            return Task.CompletedTask;
        });
        using var activity = TelemetryExtensions.Activities.StartActivity("http.request");
        using var property = LogContext.PushProperty("CorrelationId", correlationId);
        try
        {
            await next(context);
        }
        finally
        {
            // Do not record query strings, request/response bodies or raw route parameters.
            Requests.Add(1, new KeyValuePair<string, object?>("status", context.Response.StatusCode));
        }
    }
}
