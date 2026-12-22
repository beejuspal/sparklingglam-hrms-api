using System.Diagnostics.Metrics;
using HRMS.Infrastructure.Telemetry;
using Serilog.Context;

namespace HRMS.Api.Middleware;

public sealed class CorrelationMiddleware(RequestDelegate next, IWebHostEnvironment environment)
{
    private static readonly Counter<long> Requests = TelemetryExtensions.Meter.CreateCounter<long>("hrms.http.requests");

    public async Task InvokeAsync(HttpContext context)
    {
        // Server-created IDs avoid reflecting attacker-controlled header content into logs.
        var correlationId = Guid.NewGuid().ToString("N");
        context.TraceIdentifier = correlationId;
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        // When the built web app is deployed in wwwroot, its pages and files need a different policy from the API.
        var path = context.Request.Path;
        var webApp = !path.StartsWithSegments("/api") && !path.StartsWithSegments("/health") && !path.StartsWithSegments("/openapi") &&
            !path.StartsWithSegments("/swagger") && environment.WebRootFileProvider.GetFileInfo("index.html").Exists;
        context.Response.OnStarting(() =>
        {
            context.Response.Headers["X-Correlation-ID"] = correlationId;
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.XFrameOptions = "DENY";
            // Built asset names change with their content, so browsers may keep them.
            context.Response.Headers.CacheControl = webApp && path.StartsWithSegments("/assets") && context.Response.StatusCode is 200 or 304
                ? "public, max-age=31536000, immutable" : "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            // The development-only Swagger test page needs its own scripts and styles; everything else stays locked down.
            context.Response.Headers.ContentSecurityPolicy = environment.IsDevelopment() && path.StartsWithSegments("/swagger")
                ? "default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'"
                : webApp
                    ? "default-src 'self'; img-src 'self' data: blob:; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'"
                    : "default-src 'none'; frame-ancestors 'none'";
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
