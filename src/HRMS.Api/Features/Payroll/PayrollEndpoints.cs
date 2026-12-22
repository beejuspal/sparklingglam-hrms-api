using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;

namespace HRMS.Api.Features.Payroll;

public static class PayrollEndpoints
{
    public static IServiceCollection AddPayroll(this IServiceCollection services) => services.AddScoped<PayrollService>();

    public static IEndpointRouteBuilder MapPayroll(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/payroll").WithTags("Payroll").RequireAuthorization().AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PayrollFailureFilter>();
        group.MapGet("/salary/employees", async (HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(new { Items = await s.SalaryEmployeesAsync(Me(c), ct) }));
        group.MapGet("/salary/employees/{id:guid}/structures", async (Guid id, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(new { Items = await s.EmployeeStructuresAsync(Me(c), id, ct) }));
        group.MapPost("/salary/employees/{id:guid}/structures", async (Guid id, SalaryStructureInput input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.CreateStructureAsync(Me(c), id, input, ct)));
        group.MapGet("/settings/{fiscalYear:int}", async (int fiscalYear, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.SettingsAsync(Me(c), fiscalYear, ct)));
        group.MapPost("/settings/{fiscalYear:int}", async (int fiscalYear, PayrollSettingsInput input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.SaveSettingsAsync(Me(c), fiscalYear, input, ct)));
        group.MapGet("/go-live", async (HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.GoLiveAsync(Me(c), ct)));
        group.MapPost("/go-live", async (GoLiveInput input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.SetGoLiveAsync(Me(c), input, ct)));
        group.MapGet("/runs", async (HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(new { Items = await s.RunsAsync(Me(c), ct) }));
        group.MapPost("/runs", async (PayrollRunCreate input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.CreateRunAsync(Me(c), input, ct)));
        group.MapGet("/runs/{id:guid}", async (Guid id, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.RunAsync(Me(c), id, ct)));
        group.MapPost("/runs/{id:guid}/employees/{employee:guid}/adjustment", async (Guid id, Guid employee, PaidDaysAdjustmentInput input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.AdjustPaidDaysAsync(Me(c), id, employee, input, ct)));
        group.MapGet("/runs/{id:guid}/export", async (Guid id, HttpContext c, PayrollService s, CancellationToken ct) =>
        {
            c.Response.Headers.CacheControl = "private, no-store";
            var file = await s.ExportRunAsync(Me(c), id, ct);
            return Results.File(file.Content, "text/csv; charset=utf-8", file.FileName);
        });
        group.MapPost("/runs/{id:guid}/recalculate", async (Guid id, PayrollRunAction input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.RecalculateAsync(Me(c), id, input, ct)));
        group.MapPost("/runs/{id:guid}/employees/{employee:guid}/festival", async (Guid id, Guid employee, FestivalInput input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.SetFestivalAsync(Me(c), id, employee, input, ct)));
        foreach (var (path, action) in new[] { ("submit", "Submit"), ("approve", "Approve"), ("reject", "Reject") })
        {
            var transition = action;
            group.MapPost("/runs/{id:guid}/" + path, async (Guid id, PayrollRunAction input, HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(await s.TransitionAsync(Me(c), id, transition, input, ct)));
        }
        group.MapGet("/payslips/me", async (HttpContext c, PayrollService s, CancellationToken ct) => Results.Ok(new { Items = await s.MyPayslipsAsync(Me(c), ct) }));
        group.MapGet("/payslips/{line:guid}", async (Guid line, HttpContext c, PayrollService s, CancellationToken ct) =>
        {
            c.Response.Headers.CacheControl = "private, no-store";
            return Results.Ok(await s.PayslipAsync(Me(c), line, ct));
        });
        return endpoints;
    }

    private static MeResponse Me(HttpContext c) => (MeResponse)c.Items[AuthHttp.MeKey]!;
}

public sealed class PayrollFailureFilter(ILogger<PayrollFailureFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (PeopleFailure error) { return AuthHttp.Problem(error.Code, error.Status, error.Message); }
        catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number is 2601 or 2627 or 547 or 1205)
        { logger.LogWarning("Payroll write conflict with SQL category {SqlErrorNumber}", error.Number); return AuthHttp.Problem("payroll_conflict", 409, "This payroll record changed or conflicts with another. Reload and try again."); }
    }
}
