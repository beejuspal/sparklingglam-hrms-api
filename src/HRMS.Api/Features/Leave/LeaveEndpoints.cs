using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;

namespace HRMS.Api.Features.Leave;

public static class LeaveEndpoints
{
    public static IServiceCollection AddLeave(this IServiceCollection services) => services.AddScoped<SimpleLeaveService>();
    public static IEndpointRouteBuilder MapLeave(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/leave").WithTags("Leave").RequireAuthorization().AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<SimpleLeaveFailureFilter>();
        group.MapPost("/quote", async (LeaveQuoteInput input, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.QuoteAsync(Me(c), input, ct)));
        group.MapPost("/requests", async (LeaveRequestInput input, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.CreateAsync(Me(c), input, ct)));
        group.MapGet("/requests", async (HttpContext c, SimpleLeaveService s, CancellationToken ct, string scope = "own", string? status = null, int page = 1, int pageSize = 20) => Results.Ok(await s.ListAsync(Me(c), scope, status, page, pageSize, ct)));
        group.MapGet("/requests/{id:guid}", async (Guid id, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.DetailAsync(Me(c), id, ct)));
        foreach (var (path, action) in new[] { ("approve", "Approve"), ("reject", "Reject"), ("cancel", "Cancel") })
        {
            var decision = action;
            group.MapPost("/requests/{id:guid}/" + path, async (Guid id, LeaveDecisionInput input, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.DecideAsync(Me(c), id, decision, input, ct)));
        }
        group.MapGet("/me/approved-days", async (string from, string to, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(new { Items = await s.ApprovedDaysAsync(Me(c), Employee(c), from, to, ct) }));
        group.MapGet("/employees/{id:guid}/approved-days", async (Guid id, string from, string to, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(new { Items = await s.ApprovedDaysAsync(Me(c), id, from, to, ct) }));
        group.MapGet("/types", async (HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(new { Items = await s.TypesAsync(Me(c), ct) }));
        group.MapGet("/allowance", async (SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.AllowanceAsync(ct)));
        group.MapPost("/allowance", async (LeaveAllowanceUpdate input, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.UpdateAllowanceAsync(Me(c), input, ct)));
        group.MapGet("/me/balances", async (HttpContext c, SimpleLeaveService s, CancellationToken ct, string? date = null) => Results.Ok(new { Items = await s.BalancesAsync(Me(c), Employee(c), date, ct) }));
        group.MapGet("/employees/{id:guid}/balances", async (Guid id, HttpContext c, SimpleLeaveService s, CancellationToken ct, string? date = null) => Results.Ok(new { Items = await s.BalancesAsync(Me(c), id, date, ct) }));
        group.MapPost("/evidence", async (LeaveEvidenceInput input, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(await s.UploadAsync(Me(c), input, ct)));
        group.MapGet("/evidence/{id:guid}", async (Guid id, HttpContext c, SimpleLeaveService s, CancellationToken ct) =>
        {
            var file = await s.EvidenceAsync(Me(c), id, ct);
            c.Response.Headers.CacheControl = "private, no-store"; c.Response.Headers.Pragma = "no-cache"; c.Response.Headers.XContentTypeOptions = "nosniff"; c.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.File(file.Content, file.ContentType, $"leave-evidence-{id:N}" + (file.ContentType == "application/pdf" ? ".pdf" : ".png"), enableRangeProcessing: false);
        });
        group.MapGet("/requests/{id:guid}/deliveries", async (Guid id, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(new { Items = await s.DeliveriesAsync(Me(c), id, ct) }));
        group.MapPost("/requests/{id:guid}/retry-notifications", async (Guid id, LeaveDecisionInput input, HttpContext c, SimpleLeaveService s, CancellationToken ct) => Results.Ok(new { Retried = await s.RetryNotificationsAsync(Me(c), id, input, ct) }));
        return endpoints;
    }
    private static MeResponse Me(HttpContext c) => (MeResponse)c.Items[AuthHttp.MeKey]!;
    private static Guid Employee(HttpContext c) => Me(c).EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required.");
}
public sealed class SimpleLeaveFailureFilter(ILogger<SimpleLeaveFailureFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (PeopleFailure error) { return AuthHttp.Problem(error.Code, error.Status, error.Message); }
        catch (Microsoft.Data.SqlClient.SqlException error) when (error.Number is 2601 or 2627 or 547 or 1205)
        { logger.LogWarning("Leave write conflict with SQL category {SqlErrorNumber}", error.Number); return AuthHttp.Problem("leave_conflict", 409, "The request changed or overlaps another request. Reload and review it."); }
    }
}
