using HRMS.Api.Features.Attendance;
using HRMS.Api.Features.AttendanceCorrections;
using HRMS.Api.Features.Audit;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.Calendar;
using HRMS.Api.Features.EmployeePhotos;
using HRMS.Api.Features.Leave;
using HRMS.Api.Features.Payroll;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Scheduling;
using HRMS.Api.Features.System.GetStatus;
using HRMS.Api.Features.Users;
using HRMS.Api.Middleware;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.LeaveNotifications;
using HRMS.Infrastructure.Telemetry;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddLocalSettings(args);
builder.Services.AddSerilog(configuration => configuration
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.Console());
builder.Services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
{
    context.ProblemDetails.Extensions["correlationId"] = context.HttpContext.TraceIdentifier;
});
builder.Services.AddExceptionHandler<SafeExceptionHandler>();
builder.Services.AddOpenApi();
// Behind a TLS-terminating proxy such as Azure App Service, take the client address and scheme from the proxy's headers.
// Leave this off when clients can reach the app directly, because they could then forge both.
var trustProxy = builder.Configuration.GetValue<bool>("Proxy:TrustForwardedHeaders");
if (trustProxy)
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });
}
builder.Services.AddSingleton<SqlConnectionFactory>();
builder.Services.AddSingleton<DatabaseReadiness>();
builder.Services.AddHrmsTelemetry(builder.Configuration, "hrms-api");
builder.Services.AddPasswordlessAuthentication(builder.Configuration);
builder.Services.AddPeople();
builder.Services.AddScheduling();
builder.Services.AddSingleton<LeaveNotificationOutbox>();
builder.Services.AddLeave();
builder.Services.AddPayroll();
builder.Services.AddUsers();
builder.Services.AddAudit();
builder.Services.AddEmployeePhotos();
builder.Services.AddBasicAttendance(builder.Configuration);
builder.Services.AddAttendanceCorrections(builder.Configuration);

var app = builder.Build();
if (trustProxy) app.UseForwardedHeaders();
app.UseMiddleware<CorrelationMiddleware>();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.Use(async (context, next) =>
{
    long? limit = context.Request.Path.StartsWithSegments("/api/v1/auth") ? 4096 :
        context.Request.Path.StartsWithSegments("/api/v1/people") ? 400 * 1024 :
        context.Request.Path.StartsWithSegments("/api/v1/attendance") ? 4096 :
        context.Request.Path.StartsWithSegments("/api/v1/attendance-corrections") ? 16 * 1024 :
        context.Request.Path.StartsWithSegments("/api/v1/leave/evidence") ? 3 * 1024 * 1024 :
        context.Request.Path.StartsWithSegments("/api/v1/leave") ? 32 * 1024 :
        context.Request.Path.StartsWithSegments("/api/v1/scheduling") ? 32 * 1024 :
        context.Request.Path.StartsWithSegments("/api/v1/payroll") || context.Request.Path.StartsWithSegments("/api/v1/users") ? 32 * 1024 : null;
    if (limit is not null && context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        bodySize.MaxRequestBodySize = limit;
    if (limit is not null && context.Request.ContentLength > limit)
    {
        await AuthHttp.Problem("request_too_large", 413, "The request is too large.").ExecuteAsync(context);
        return;
    }
    await next(context);
});
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}
// Serves the built web app when a release package puts it in wwwroot; in development Vite serves it instead.
var hasWebApp = app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists;
if (hasWebApp) app.UseDefaultFiles().UseStaticFiles();
app.UseCors("BrowserAuth");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    // Test page at /swagger. Sign in through the web app first; the browser shares that session with this localhost port.
    // Changes need the CSRF token, and some need an idempotency key, so both are added to each request.
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "HRMS API");
        // Not an async function: the page rebuilds it without that keyword, so it returns a promise instead.
        options.UseRequestInterceptor("(req) => { if (!req.method || req.method === 'GET') return req; return fetch('/api/v1/auth/csrf', { credentials: 'same-origin' }).then((response) => response.json()).then((token) => { req.headers['X-CSRF-TOKEN'] = token.requestToken; if (!req.headers['Idempotency-Key']) req.headers['Idempotency-Key'] = crypto.randomUUID(); return req; }); }");
    });
}
// Client-side routes load the web app. API and health paths keep returning their own 404s.
if (hasWebApp) app.MapFallbackToFile("{*path:regex(^(?!(api|health)(/|$)).*$):nonfile}", "index.html");
app.MapGetStatus();
app.MapPasswordlessAuthentication();
app.MapPeople();
app.MapScheduling();
app.MapCalendarDates();
app.MapLeave();
app.MapPayroll();
app.MapUsers();
app.MapAudit();
app.MapEmployeePhotos();
app.MapBasicAttendance();
app.MapAttendanceCorrections();
app.MapGet("/health/live", () => TypedResults.Ok(new { status = "Healthy" })).ExcludeFromDescription();
app.MapGet("/health/ready", async (DatabaseReadiness database, CancellationToken cancellationToken) =>
{
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));
    try
    {
        if (await database.CheckAsync(timeout.Token))
        {
            return Results.Ok(new { status = "Healthy" });
        }
    }
    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
    {
        // Readiness timeouts are a dependency failure, not a leaked exception.
    }
    return Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable);
}).ExcludeFromDescription();
app.Run();

public partial class Program;
