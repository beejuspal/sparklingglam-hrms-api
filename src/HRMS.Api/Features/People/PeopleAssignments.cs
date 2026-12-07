using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.People;

public sealed partial class PeopleService
{
    private const string EligibleApprover = "u.Status='Active' AND u.IsEmploymentEligible=1 AND (u.EmployeeId IS NULL OR EXISTS(SELECT 1 FROM people.Employees e WHERE e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id AND e.Status='Active' AND e.JoiningDate<=@Today AND (e.LeavingDate IS NULL OR e.LeavingDate>=@Today))) AND EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code=@Permission)";
    private static string ApprovalPermission(string? kind) => kind switch { "Leave" => "leave.request.approve", "AttendanceCorrection" => "attendance.correction.approve", _ => throw PeopleFailure.Invalid() };
    public async Task<ApproverItem[]> ApproversAsync(string? kind, string? search, CancellationToken ct)
    {
        var permission = ApprovalPermission(kind);
        if ((search?.Length ?? 0) > 100) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct);
        var today = await TodayAsync(c, null, ct);
        return (await c.QueryAsync<ApproverItem>(Cmd($"SELECT TOP(50) u.Id,u.DisplayName,u.Email FROM auth.Users u WHERE u.OrganizationId=@Org AND {EligibleApprover} AND (@Search='' OR CHARINDEX(@Search,u.DisplayName)>0 OR CHARINDEX(@Search,u.Email)>0) ORDER BY u.DisplayName,u.Id;", new { Org, Today = today, Permission = permission, Search = search ?? "" }, null, ct))).ToArray();
    }

    public async Task<AssignmentsResponse> AssignmentsAsync(MeResponse me, Guid employee, CancellationToken ct)
    {
        _ = await GetEmployeeAsync(me, employee, ct);
        await using var c = await connections.OpenAsync(ct);
        var args = new { Org, Employee = employee };
        const string dates = "CONVERT(varchar(10),EffectiveFrom,23) EffectiveFrom,CONVERT(varchar(10),EffectiveTo,23) EffectiveTo";
        var employment = (await c.QueryAsync<EmploymentItem>(Cmd($"SELECT Id,DepartmentId,DesignationId,WorkLocationId,EmploymentType,{dates} FROM people.EmployeeEmploymentHistory WHERE OrganizationId=@Org AND EmployeeId=@Employee ORDER BY EffectiveFrom DESC,Id;", args, null, ct))).ToArray();
        var managers = (await c.QueryAsync<ManagerItem>(Cmd($"SELECT Id,ManagerEmployeeId,{dates} FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee ORDER BY EffectiveFrom DESC,Id;", args, null, ct))).ToArray();
        var approvers = (await c.QueryAsync<ApproverAssignmentItem>(Cmd($"SELECT Id,ApproverUserId,RequestKind,{dates} FROM people.ApprovalAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee ORDER BY EffectiveFrom DESC,Id;", args, null, ct))).ToArray();
        return new(employment, managers, approvers);
    }

    public Task<EmployeeItem> AddEmploymentAsync(Guid employee, EmploymentInput input, Guid actor, CancellationToken ct)
    {
        if (!Code(input.EmploymentType)) throw PeopleFailure.Invalid();
        return AddAssignmentAsync(employee, "employment", input, input.EffectiveFrom, input.EffectiveTo, input.Version, actor, ct);
    }
    public Task<EmployeeItem> AddManagerAsync(Guid employee, ManagerInput input, Guid actor, CancellationToken ct)
        => AddAssignmentAsync(employee, "manager", input, input.EffectiveFrom, input.EffectiveTo, input.Version, actor, ct);
    public Task<EmployeeItem> AddApproverAsync(Guid employee, ApproverInput input, Guid actor, CancellationToken ct)
    {
        _ = ApprovalPermission(input.RequestKind);
        return AddAssignmentAsync(employee, "approver", input, input.EffectiveFrom, input.EffectiveTo, input.Version, actor, ct);
    }
    private static string AssignmentTable(string kind) => kind switch { "employment" => "people.EmployeeEmploymentHistory", "manager" => "people.EmployeeManagerAssignments", "approver" => "people.ApprovalAssignments", _ => throw PeopleFailure.Missing() };
    private async Task<EmployeeItem> AddAssignmentAsync(Guid employee, string kind, object input, string fromText, string? toText, string version, Guid actor, CancellationToken ct)
    {
        var from = Date(fromText); var to = toText is null ? (DateTime?)null : Date(toText);
        if (to <= from) throw PeopleFailure.Invalid();
        var table = AssignmentTable(kind);
        await using var c = await connections.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        var row = await EmployeeAsync(c, employee, tx, ct); CheckVersion(row, version);
        if (from < row.JoiningDate || (row.LeavingDate is { } leaving && (from > leaving || to is null || to > leaving.AddDays(1)))) throw PeopleFailure.Invalid();
        var requestKind = (input as ApproverInput)?.RequestKind;
        var predicate = kind == "approver" ? "AND RequestKind=@RequestKind" : "";
        var args = new DynamicParameters(new { Org, Employee = employee, From = from, To = to, RequestKind = requestKind, Actor = actor, Id = Guid.NewGuid() });
        // A successor closes only an earlier open interval. Historical finite intervals are never silently rewritten.
        await c.ExecuteAsync(Cmd($"UPDATE {table} SET EffectiveTo=@From WHERE OrganizationId=@Org AND EmployeeId=@Employee AND EffectiveTo IS NULL AND EffectiveFrom<@From {predicate};", args, tx, ct));
        if (await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM {table} WHERE OrganizationId=@Org AND EmployeeId=@Employee AND (@To IS NULL OR EffectiveFrom<@To) AND (EffectiveTo IS NULL OR EffectiveTo>@From) {predicate};", args, tx, ct)) != 0) throw PeopleFailure.Conflict("The assignment overlaps an existing effective period.");
        if (input is EmploymentInput employment)
        {
            var valid = await c.ExecuteScalarAsync<int>(Cmd("SELECT (SELECT COUNT(*) FROM people.Departments WHERE OrganizationId=@Org AND Id=@DepartmentId AND IsActive=1)+(SELECT COUNT(*) FROM people.Designations WHERE OrganizationId=@Org AND Id=@DesignationId AND IsActive=1)+(SELECT COUNT(*) FROM people.WorkLocations WHERE OrganizationId=@Org AND Id=@WorkLocationId AND IsActive=1);", new { Org, employment.DepartmentId, employment.DesignationId, employment.WorkLocationId }, tx, ct));
            if (valid != 3) throw PeopleFailure.Invalid();
            args.Add("DepartmentId", employment.DepartmentId); args.Add("DesignationId", employment.DesignationId); args.Add("WorkLocationId", employment.WorkLocationId); args.Add("EmploymentType", employment.EmploymentType.Trim());
            await c.ExecuteAsync(Cmd($"INSERT {table}(Id,OrganizationId,EmployeeId,DepartmentId,DesignationId,WorkLocationId,EmploymentType,EffectiveFrom,EffectiveTo,CreatedByUserId) VALUES(@Id,@Org,@Employee,@DepartmentId,@DesignationId,@WorkLocationId,@EmploymentType,@From,@To,@Actor);", args, tx, ct));
        }
        else if (input is ManagerInput manager)
        {
            if (employee == manager.ManagerEmployeeId) throw PeopleFailure.Conflict("An employee cannot manage themselves.");
            if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM people.Employees WHERE OrganizationId=@Org AND Id=@Manager AND Status='Active' AND JoiningDate<=@From AND (LeavingDate IS NULL OR (LeavingDate>=@From AND @To IS NOT NULL AND LeavingDate>=DATEADD(day,-1,@To)));", new { Org, Manager = manager.ManagerEmployeeId, From = from, To = to }, tx, ct)) != 1) throw PeopleFailure.Invalid();
            var edges = (await c.QueryAsync<ManagerEdge>(Cmd("SELECT EmployeeId,ManagerEmployeeId,EffectiveFrom,EffectiveTo FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org;", new { Org }, tx, ct))).ToArray();
            CheckManagerCycle(edges, employee, manager.ManagerEmployeeId, from, to);
            args.Add("Manager", manager.ManagerEmployeeId);
            await c.ExecuteAsync(Cmd($"INSERT {table}(Id,OrganizationId,EmployeeId,ManagerEmployeeId,EffectiveFrom,EffectiveTo,CreatedByUserId) VALUES(@Id,@Org,@Employee,@Manager,@From,@To,@Actor);", args, tx, ct));
        }
        else if (input is ApproverInput approver)
        {
            if (row.UserId == approver.ApproverUserId) throw PeopleFailure.Conflict("An employee cannot approve their own requests.");
            var today = await TodayAsync(c, tx, ct);
            if (await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM auth.Users u WHERE u.OrganizationId=@Org AND u.Id=@Approver AND {EligibleApprover} AND (u.EmployeeId IS NULL OR EXISTS(SELECT 1 FROM people.Employees e WHERE e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.JoiningDate<=@From AND (e.LeavingDate IS NULL OR (@To IS NOT NULL AND e.LeavingDate>=DATEADD(day,-1,@To)))));", new { Org, Approver = approver.ApproverUserId, Today = today, From = from, To = to, Permission = ApprovalPermission(approver.RequestKind) }, tx, ct)) != 1) throw PeopleFailure.Invalid();
            args.Add("Approver", approver.ApproverUserId);
            await c.ExecuteAsync(Cmd($"INSERT {table}(Id,OrganizationId,EmployeeId,ApproverUserId,RequestKind,EffectiveFrom,EffectiveTo,CreatedByUserId) VALUES(@Id,@Org,@Employee,@Approver,@RequestKind,@From,@To,@Actor);", args, tx, ct));
        }
        await TouchAndAuditAsync(c, tx, employee, actor, $"{kind}.assigned", ct);
        var result = await EmployeeAsync(c, employee, tx, ct);
        await tx.CommitAsync(ct);
        return result.ToItem();
    }

    private Task TouchAndAuditAsync(SqlConnection c, DbTransaction tx, Guid employee, Guid actor, string action, CancellationToken ct)
        => c.ExecuteAsync(Cmd("UPDATE people.Employees SET UpdatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Org AND Id=@Id; INSERT people.ChangeAuditLogs(Id,OrganizationId,ActorUserId,EntityId,Action) VALUES(NEWID(),@Org,@Actor,@Id,@Action);", new { Org, Id = employee, Actor = actor, Action = action }, tx, ct));

    public async Task<EmployeeItem> EndAssignmentAsync(Guid employee, string kind, Guid assignment, EndAssignmentInput input, Guid actor, CancellationToken ct)
    {
        var table = AssignmentTable(kind); var to = Date(input.EffectiveTo);
        await using var c = await connections.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        CheckVersion(await EmployeeAsync(c, employee, tx, ct), input.Version);
        // End can only shorten an interval; it cannot erase history or extend into another assignment.
        if (await c.ExecuteAsync(Cmd($"UPDATE {table} SET EffectiveTo=@To WHERE OrganizationId=@Org AND EmployeeId=@Employee AND Id=@Assignment AND EffectiveFrom<@To AND (EffectiveTo IS NULL OR @To<EffectiveTo);", new { Org, Employee = employee, Assignment = assignment, To = to }, tx, ct)) != 1) throw PeopleFailure.Conflict("The end date must shorten an existing assignment and follow its start date.");
        await TouchAndAuditAsync(c, tx, employee, actor, $"{kind}.ended", ct);
        var result = await EmployeeAsync(c, employee, tx, ct);
        await tx.CommitAsync(ct);
        return result.ToItem();
    }

    internal sealed class ManagerEdge
    {
        public Guid EmployeeId { get; set; }
        public Guid ManagerEmployeeId { get; set; }
        public DateTime EffectiveFrom { get; set; }
        public DateTime? EffectiveTo { get; set; }
    }
    internal static void CheckManagerCycle(ManagerEdge[] edges, Guid employee, Guid manager, DateTime from, DateTime? to)
    {
        var pending = new Stack<(Guid Node, DateTime From, DateTime To)>();
        var seen = new HashSet<(Guid, DateTime, DateTime)>();
        pending.Push((manager, from, to ?? DateTime.MaxValue.Date));
        while (pending.TryPop(out var current))
        {
            if (current.Node == employee) throw PeopleFailure.Conflict("The reporting hierarchy would contain a cycle during this effective period.");
            if (!seen.Add(current)) continue;
            if (seen.Count > 10000) throw PeopleFailure.Conflict("The reporting hierarchy is too complex to change safely.");
            foreach (var edge in edges.Where(edge => edge.EmployeeId == current.Node))
            {
                var start = edge.EffectiveFrom > current.From ? edge.EffectiveFrom : current.From;
                var end = (edge.EffectiveTo ?? DateTime.MaxValue.Date) < current.To ? edge.EffectiveTo ?? DateTime.MaxValue.Date : current.To;
                if (start < end) pending.Push((edge.ManagerEmployeeId, start, end));
            }
        }
    }
}
