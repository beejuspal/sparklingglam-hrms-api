using System.Text.Json;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;

namespace HRMS.Api.Features.Attendance;

public static class AttendanceEndpoints
{
    public static IServiceCollection AddBasicAttendance(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<BasicAttendanceOptions>().Bind(configuration.GetSection("Attendance"))
            .Validate(options => options.IsValid(), "Configure same-day office hours in HH:mm format with start before end and a check-out grace of 0 to 720 minutes.").ValidateOnStart();
        return services.AddScoped<AttendanceScheduleResolver>().AddScoped<AttendanceService>().AddScoped<MonthlySummaryService>();
    }

    public static IEndpointRouteBuilder MapBasicAttendance(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/attendance").WithTags("Attendance").RequireAuthorization()
            .AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PeopleErrorFilter>();
        group.MapGet("/current", async (HttpContext context, AttendanceService service, CancellationToken ct) =>
            Results.Ok(await service.CurrentAsync(Me(context), ct))).RequireAuthorization("permission:attendance.read.own");
        group.MapGet("/me", async (HttpContext context, AttendanceService service, CancellationToken ct, string? from = null, string? to = null, int page = 1, int pageSize = 20) =>
            Results.Ok(await service.HistoryAsync(Me(context), Me(context).EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required for attendance."), from, to, page, pageSize, ct))).RequireAuthorization("permission:attendance.read.own");
        group.MapGet("/employees/{id:guid}", async (Guid id, HttpContext context, AttendanceService service, CancellationToken ct, string? from = null, string? to = null, int page = 1, int pageSize = 20) =>
            Results.Ok(await service.HistoryAsync(Me(context), id, from, to, page, pageSize, ct)));
        group.MapGet("/monthly-summary", async (HttpContext context, MonthlySummaryService service, CancellationToken ct, int? bsYear = null, int? bsMonth = null) =>
            Results.Ok(await service.GetAsync(Me(context), bsYear, bsMonth, ct)));
        MapAction(group, "/check-in", "check-in"); MapAction(group, "/check-out", "check-out");
        return endpoints;
    }
    private static void MapAction(RouteGroupBuilder group, string path, string operation)
    {
        group.MapPost(path, async (JsonElement input, HttpContext context, AttendanceService service, CancellationToken ct) =>
        {
            if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any()) throw PeopleFailure.Invalid();
            var header = context.Request.Headers["Idempotency-Key"];
            if (header.Count != 1 || !Guid.TryParseExact(header.ToString(), "D", out var key) || key == Guid.Empty) throw PeopleFailure.Invalid();
            return Results.Ok(await service.MutateAsync(Me(context), operation, key, ct));
        }).RequireAuthorization("permission:attendance.write.own").RequireRateLimiting("auth-session");
    }
    private static MeResponse Me(HttpContext context) => (MeResponse)context.Items[AuthHttp.MeKey]!;
}
