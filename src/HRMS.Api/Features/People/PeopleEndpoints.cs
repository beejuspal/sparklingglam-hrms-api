using Dapper;
using HRMS.Api.Features.Authentication;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.People;

public static class PeopleEndpoints
{
    public static IServiceCollection AddPeople(this IServiceCollection services) => services.AddScoped<PeopleService>();
    public static IEndpointRouteBuilder MapPeople(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/people").WithTags("People").RequireAuthorization().AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PeopleErrorFilter>();
        group.MapGet("/lookups/{kind}", async (string kind, HttpContext context, PeopleService service, CancellationToken ct) =>
        {
            var me = Current(context);
            if (!me.Permissions.Any(value => value is "employees.read" or "employees.read.own" or "employees.read.team" or "employees.create" or "employees.update")) return AuthHttp.Problem("forbidden", 403, "You do not have permission for this action.");
            return Results.Ok(new { items = await service.LookupsAsync(kind, ct) });
        });
        group.MapPost("/lookups/{kind}", async (string kind, LookupInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.SaveLookupAsync(kind, null, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        group.MapPost("/lookups/{kind}/{id:guid}", async (string kind, Guid id, LookupInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.SaveLookupAsync(kind, id, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        group.MapGet("/employees", async (HttpContext context, PeopleService service, CancellationToken ct, string scope = "all", string? search = null, string? status = null, Guid? departmentId = null, int page = 1, int pageSize = 20) => Results.Ok(await service.EmployeesAsync(Current(context), scope, search, status, departmentId, page, pageSize, ct)));
        group.MapGet("/employees/{id:guid}", async (Guid id, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.GetEmployeeAsync(Current(context), id, ct)));
        group.MapPost("/employees", async (EmployeeInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.SaveEmployeeAsync(null, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.create");
        group.MapPost("/employees/{id:guid}", async (Guid id, EmployeeInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.SaveEmployeeAsync(id, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        group.MapGet("/employees/{id:guid}/assignments", async (Guid id, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.AssignmentsAsync(Current(context), id, ct)));
        group.MapGet("/approvers", async (PeopleService service, CancellationToken ct, string? requestKind = null, string? search = null) => Results.Ok(new { items = await service.ApproversAsync(requestKind, search, ct) })).RequireAuthorization("permission:employees.update");
        group.MapPost("/employees/{id:guid}/employment", async (Guid id, EmploymentInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.AddEmploymentAsync(id, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        group.MapPost("/employees/{id:guid}/manager", async (Guid id, ManagerInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.AddManagerAsync(id, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        group.MapPost("/employees/{id:guid}/approver", async (Guid id, ApproverInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.AddApproverAsync(id, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        group.MapPost("/employees/{id:guid}/{kind}/{assignment:guid}/end", async (Guid id, string kind, Guid assignment, EndAssignmentInput input, HttpContext context, PeopleService service, CancellationToken ct) => Results.Ok(await service.EndAssignmentAsync(id, kind, assignment, input, Current(context).Id, ct))).RequireAuthorization("permission:employees.update");
        return endpoints;
    }
    private static MeResponse Current(HttpContext context) => (MeResponse)context.Items[AuthHttp.MeKey]!;
}

public sealed class PeopleErrorFilter(ILogger<PeopleErrorFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        try { return await next(invocation); }
        catch (PeopleFailure error) { return AuthHttp.Problem(error.Code, error.Status, error.Message); }
        catch (SqlException error) when (error.Number is 2601 or 2627 or 547 or 1205)
        {
            // Retain a diagnosable numeric category without SQL text, identifiers or parameter values.
            logger.LogWarning("Business write conflict with SQL category {SqlErrorNumber}", error.Number);
            return AuthHttp.Problem("people_conflict", 409, "This change conflicts with another record. Reload and check its references.");
        }
    }
}
