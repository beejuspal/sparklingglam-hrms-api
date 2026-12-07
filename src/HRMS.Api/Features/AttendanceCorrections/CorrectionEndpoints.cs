using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.AttendanceCorrections;

public static class CorrectionEndpoints
{
    public static IServiceCollection AddAttendanceCorrections(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<AttendanceCorrectionOptions>(configuration.GetSection("AttendanceCorrections"));
        return services.AddScoped<CorrectionService>();
    }
    public static IEndpointRouteBuilder MapAttendanceCorrections(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/attendance-corrections").WithTags("Attendance corrections").RequireAuthorization()
            .AddEndpointFilter<AuthRequestFilter>().AddEndpointFilter<PeopleErrorFilter>();
        group.MapGet("/policy", (HttpContext context, IOptions<AttendanceCorrectionOptions> configured) =>
        {
            if (!Current(context).Permissions.Any(code => code is "attendance.correction.create" or "attendance.correction.approve" or "attendance.correction.manage"))
                return AuthHttp.Problem("forbidden", 403, "You do not have permission for attendance corrections.");
            var policy = configured.Value;
            return policy.IsValid() ? Results.Ok(new { policy.WindowDays, policy.MaximumSessionHours }) :
                AuthHttp.Problem("people_conflict", 409, "An approved correction policy must be configured before submitting corrections.");
        });
        group.MapGet("", async (HttpContext context, CorrectionService service, CancellationToken ct, string scope = "own", string? status = null, int page = 1, int pageSize = 20) =>
            Results.Ok(await service.ListAsync(Current(context), scope, status, page, pageSize, ct)));
        group.MapGet("/{id:guid}", async (Guid id, HttpContext context, CorrectionService service, CancellationToken ct) => Results.Ok(await service.GetAsync(Current(context), id, ct)));
        group.MapPost("", async (CorrectionInput input, HttpContext context, CorrectionService service, CancellationToken ct) => Results.Ok(await service.CreateAsync(Current(context), input, ct))).RequireAuthorization("permission:attendance.correction.create");
        group.MapPost("/{id:guid}/revise", async (Guid id, CorrectionRevision input, HttpContext context, CorrectionService service, CancellationToken ct) => Results.Ok(await service.ReviseAsync(Current(context), id, input, ct))).RequireAuthorization("permission:attendance.correction.create");
        group.MapPost("/{id:guid}/cancel", async (Guid id, CorrectionDecision input, HttpContext context, CorrectionService service, CancellationToken ct) => Results.Ok(await service.CancelAsync(Current(context), id, input, ct))).RequireAuthorization("permission:attendance.correction.create");
        group.MapPost("/{id:guid}/reassign", async (Guid id, CorrectionDelegation input, HttpContext context, CorrectionService service, CancellationToken ct) => Results.Ok(await service.ReassignAsync(Current(context), id, input, ct))).RequireAuthorization("permission:attendance.correction.manage");
        foreach (var (route, action) in new[] { ("approve", "Approved"), ("reject", "Rejected"), ("more-information", "MoreInformationRequired") })
            group.MapPost($"/{{id:guid}}/{route}", async (Guid id, CorrectionDecision input, HttpContext context, CorrectionService service, CancellationToken ct) => Results.Ok(await service.DecideAsync(Current(context), id, action, input, ct))).RequireAuthorization("permission:attendance.correction.approve");
        return endpoints;
    }
    private static MeResponse Current(HttpContext context) => (MeResponse)context.Items[AuthHttp.MeKey]!;
}
