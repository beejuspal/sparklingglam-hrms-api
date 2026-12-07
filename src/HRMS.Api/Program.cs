using HRMS.Api.Features.Attendance;
using HRMS.Api.Features.AttendanceCorrections;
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
builder.Services.AddEmployeePhotos();
builder.Services.AddBasicAttendance(builder.Configuration);
builder.Services.AddAttendanceCorrections(builder.Configuration);

var app = builder.Build();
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
app.UseCors("BrowserAuth");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
app.MapGetStatus();
app.MapPasswordlessAuthentication();
app.MapPeople();
app.MapScheduling();
app.MapCalendarDates();
app.MapLeave();
app.MapPayroll();
app.MapUsers();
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
