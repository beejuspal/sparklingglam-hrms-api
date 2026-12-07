using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;

namespace HRMS.Api.Features.Scheduling;

public static class SchedulingEndpoints
{
    public static IServiceCollection AddScheduling(this IServiceCollection services) => services.AddScoped<SchedulingService>();

    public static IEndpointRouteBuilder MapScheduling(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/scheduling").WithTags("Scheduling").RequireAuthorization()
            .AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PeopleErrorFilter>();
        group.MapGet("/shifts", async (HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(new { Items = await s.ShiftsAsync(Me(c), ct) }));
        group.MapPost("/shifts", async (ShiftInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SaveShiftAsync(Me(c), null, input, ct)));
        group.MapPost("/shifts/{id:guid}/revisions", async (Guid id, ShiftInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SaveShiftAsync(Me(c), id, input, ct)));
        group.MapGet("/assignments", async (Guid employeeId, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(new { Items = await s.AssignmentsAsync(Me(c), employeeId, ct) }));
        group.MapPost("/employees/{id:guid}/assignments", async (Guid id, AssignmentInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.AssignAsync(Me(c), id, input, ct)));
        group.MapPost("/assignments/{id:guid}/end", async (Guid id, AssignmentEndInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.EndAssignmentAsync(Me(c), id, input, ct)));
        group.MapGet("/holidays", async (HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(new { Items = await s.HolidaysAsync(Me(c), ct) }));
        group.MapPost("/holidays", async (HolidayInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SaveHolidayAsync(Me(c), null, input, ct)));
        group.MapPost("/holidays/{id:guid}", async (Guid id, HolidayInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SaveHolidayAsync(Me(c), id, input, ct)));
        group.MapGet("/special-days", async (HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(new { Items = await s.SpecialDaysAsync(Me(c), ct) }));
        group.MapPost("/special-days", async (SpecialDayInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SaveSpecialDayAsync(Me(c), null, input, ct)));
        group.MapPost("/special-days/{id:guid}", async (Guid id, SpecialDayInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SaveSpecialDayAsync(Me(c), id, input, ct)));
        group.MapGet("/periods", async (HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(new { Items = await s.PeriodsAsync(Me(c), ct) }));
        group.MapPost("/periods", async (PeriodInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SavePeriodAsync(Me(c), null, input, ct)));
        group.MapPost("/periods/{id:guid}", async (Guid id, PeriodInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SavePeriodAsync(Me(c), id, input, ct)));
        group.MapGet("/me/calendar", async (string from, string to, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.CalendarAsync(Me(c), Employee(c), from, to, ct)));
        group.MapGet("/employees/{id:guid}/calendar", async (Guid id, string from, string to, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.CalendarAsync(Me(c), id, from, to, ct)));
        group.MapGet("/me/optional-holidays", async (Guid periodId, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(new { Items = await s.SelectionsAsync(Me(c), periodId, ct) }));
        group.MapPost("/me/optional-holidays", async (OptionalSelectionInput input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.SelectOptionalAsync(Me(c), input, ct)));
        group.MapPost("/me/optional-holidays/{id:guid}/cancel", async (Guid id, OptionalSelectionCancellation input, HttpContext c, SchedulingService s, CancellationToken ct) => Results.Ok(await s.CancelOptionalAsync(Me(c), id, input, ct)));
        return endpoints;
    }
    private static MeResponse Me(HttpContext context) => (MeResponse)context.Items[AuthHttp.MeKey]!;
    private static Guid Employee(HttpContext context) => Me(context).EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required for a personal calendar.");
}
