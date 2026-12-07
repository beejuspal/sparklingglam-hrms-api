using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Leave;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Leave;

public sealed partial class SimpleLeaveService
{
    public async Task<LeaveQuote> QuoteAsync(MeResponse me, LeaveQuoteInput input, CancellationToken ct)
    {
        Require(me, "leave.request.create");
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var resolved = await ResolveQuoteAsync(c, tx, me, input, ct);
        await tx.CommitAsync(ct); return resolved.Quote;
    }
    private async Task<ResolvedQuote> ResolveQuoteAsync(SqlConnection c, DbTransaction tx, MeResponse me, LeaveQuoteInput input, CancellationToken ct)
    {
        var employee = Own(me); var from = Date(input.StartDate); var to = Date(input.EndDate);
        try { SimpleLeaveRules.ValidateRange(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to), input.DayPart); }
        catch (ArgumentException) { throw PeopleFailure.Invalid(); }
        var profile = await EmployeeAsync(c, tx, employee, ct) ?? throw PeopleFailure.Missing();
        if (profile.UserId != me.Id || profile.Status != "Active" || from < profile.JoiningDate || (profile.LeavingDate is { } left && to > left))
            throw PeopleFailure.Conflict("Use leave dates within this employee's employment dates.");
        var calendar = await scheduling.ResolveCalendarAsync(c, tx, employee, from, to, ct);
        var days = calendar.Days.Select(day => new LeaveQuoteDay(day.Date, input.DayPart, SimpleLeaveRules.RequestedUnits(input.DayPart), SimpleLeaveRules.WorkingUnits(input.DayPart, day.Kind), day.Kind)).ToArray();
        var warnings = new List<string>();
        if (days.Any(day => !day.WorkingUnits.HasValue)) warnings.Add("Some dates have no confirmed work calendar. Requested dates can still be submitted; working-day totals need review.");
        var reviewers = await ReviewersAsync(c, tx, employee, profile.UserId, ct);
        if (reviewers.Length == 0) warnings.Add("No authorized reviewer is currently available. HR must provide review access for this request.");
        LeaveBalanceItem[]? balances = null; var exceeds = false; var block = false;
        if (input.LeaveTypeId is { } typeId)
        {
            var type = await TypeAsync(c, tx, typeId, ct);
            if (type is null || !type.IsActive) throw PeopleFailure.Missing();
            if (!type.IsPaid) warnings.Add("Unpaid leave does not use your yearly leave balance. Approved days are deducted from salary.");
            else
            {
                var check = await CheckBalanceAsync(c, tx, employee, days, ct);
                balances = check.Balances; exceeds = check.Exceeds; block = type.ExceedPolicy == "Block";
                if (exceeds) warnings.Add(block ? "This request is more than your remaining yearly leave balance and cannot be submitted."
                    : $"This request is more than your remaining yearly leave balance. {type.Name} can still be submitted for review.");
            }
        }
        return new(new(employee, Day(from), Day(to), input.DayPart, days.Sum(day => day.RequestedUnits), SimpleLeaveRules.WorkingTotal(days.Select(day => day.WorkingUnits)), warnings.ToArray(), days, balances, exceeds),
            calendar.Days.Select(day => global::System.Text.Json.JsonSerializer.Serialize(day, Json)).ToArray(), reviewers, block);
    }
    private async Task<Reviewer[]> ReviewersAsync(SqlConnection c, DbTransaction tx, Guid employee, Guid? owner, CancellationToken ct)
    {
        var rows = await c.QueryAsync<Reviewer>(Cmd("""
            SELECT u.Id,CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments m
                WHERE m.OrganizationId=u.OrganizationId AND m.EmployeeId=@Employee AND m.ManagerEmployeeId=u.EmployeeId
                AND m.EffectiveFrom<=@Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo>@Today)) THEN 1 ELSE 0 END) IsManager
            FROM auth.Users u JOIN org.Organizations o ON o.Id=u.OrganizationId AND o.Status='Active'
            WHERE u.OrganizationId=@Org AND u.Status='Active' AND u.IsEmploymentEligible=1
            AND u.Id<>COALESCE(@Owner,'00000000-0000-0000-0000-000000000000') AND (u.EmployeeId IS NULL OR u.EmployeeId<>@Employee)
            AND ((u.EmployeeId IS NULL AND u.AccountKind='Administrator') OR EXISTS(SELECT 1 FROM people.Employees e
                WHERE e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id AND e.Status='Active'
                AND e.JoiningDate<=@Today AND (e.LeavingDate IS NULL OR e.LeavingDate>=@Today)))
            AND EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code='leave.request.approve')
            AND (EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code IN ('leave.read.all','leave.request.manage'))
                OR (EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments m WHERE m.OrganizationId=u.OrganizationId AND m.EmployeeId=@Employee
                    AND m.ManagerEmployeeId=u.EmployeeId AND m.EffectiveFrom<=@Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo>@Today))
                AND EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                    JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code='leave.read.team')));
            """, new { Org, Employee = employee, Owner = owner, Today = await TodayAsync(c, tx, ct) }, tx, ct));
        return rows.OrderByDescending(row => row.IsManager).ThenBy(row => row.Id).ToArray();
    }
    private sealed record ResolvedQuote(LeaveQuote Quote, string[] Snapshots, Reviewer[] Reviewers, bool BlockWhenExceeded);
    private sealed class Reviewer { public Guid Id { get; set; } public bool IsManager { get; set; } }
}
