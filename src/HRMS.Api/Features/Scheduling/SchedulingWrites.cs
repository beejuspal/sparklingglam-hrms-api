using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Scheduling;

public sealed partial class SchedulingService
{
    public async Task<ShiftItem> SaveShiftAsync(MeResponse me, Guid? id, ShiftInput input, CancellationToken ct)
    {
        RequireManage(me);
        var code = Code(input.Code); var name = Text(input.Name, 150); var date = Date(input.EffectiveFrom); var start = Time(input.StartTime); var end = Time(input.EndTime); var mask = Days(input.WorkingDays);
        var duration = (end.ToTimeSpan() - start.ToTimeSpan()).TotalMinutes; if (duration < 0) duration += 1440;
        if (start == end || input.GraceMinutes < 0 || input.GraceMinutes > duration || input.FullDayMinutes < 1 || input.FullDayMinutes > duration || input.HalfDayMinutes < 1 ||
            input.HalfDayMinutes > input.FullDayMinutes || input.OptionalHolidayQuota is < 0 or > 366)
            throw PeopleFailure.Invalid();
        var zone = Text(input.TimeZoneId, 100);
        try { _ = ShiftWindow.ForDate(DateOnly.FromDateTime(date), start, end, zone); }
        catch (Exception error) when (error is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException) { throw PeopleFailure.Conflict("Use a valid timezone and shift endpoints that are not ambiguous or nonexistent local times."); }
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        ShiftItem? before = null; var shift = id ?? Guid.NewGuid();
        if (id.HasValue)
        {
            var row = await c.QuerySingleOrDefaultAsync<ShiftRow>(Cmd("SELECT Id,Code,Name,Version FROM scheduling.WorkShifts WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = shift }, tx, ct)) ?? throw PeopleFailure.Missing();
            Check(row.Version, input.Version); if (row.Code != code) throw PeopleFailure.Conflict("A shift code is stable. Create a new shift for a different code.");
            before = await ShiftAsync(c, tx, shift, ct);
            if (before.Revisions.Length > 0 && date <= Date(before.Revisions[^1].EffectiveFrom)) throw PeopleFailure.Conflict("A revision must start after the shift's latest revision. Existing revisions are immutable.");
            await c.ExecuteAsync(Cmd("UPDATE scheduling.WorkShifts SET Name=@Name,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = shift, Name = name, Now }, tx, ct));
        }
        else
            await c.ExecuteAsync(Cmd("INSERT scheduling.WorkShifts(Id,OrganizationId,Code,Name) VALUES(@Id,@Org,@Code,@Name);", new { Id = shift, Org, Code = code, Name = name }, tx, ct));
        await c.ExecuteAsync(Cmd("""
            INSERT scheduling.ShiftRevisions(Id,OrganizationId,ShiftId,Name,EffectiveFrom,TimeZoneId,StartTime,EndTime,WorkingDaysMask,GraceMinutes,FullDayMinutes,HalfDayMinutes,OvertimeEligible,OptionalHolidayQuota,IsActive,CreatedByUserId)
            VALUES(NEWID(),@Org,@Shift,@Name,@From,@Zone,@Start,@End,@Mask,@Grace,@Full,@Half,@Overtime,@Quota,@Active,@Actor);
            """, new { Org, Shift = shift, Name = name, From = date, Zone = zone, Start = start.ToTimeSpan(), End = end.ToTimeSpan(), Mask = mask, Grace = input.GraceMinutes, Full = input.FullDayMinutes, Half = input.HalfDayMinutes, Overtime = input.OvertimeEligible, Quota = input.OptionalHolidayQuota, Active = input.IsActive, Actor = me.Id }, tx, ct));
        var affected = await c.QueryAsync<Guid>(Cmd("SELECT DISTINCT EmployeeId FROM scheduling.EmployeeShiftAssignments WHERE OrganizationId=@Org AND ShiftId=@Shift AND (EffectiveTo IS NULL OR EffectiveTo>@From);", new { Org, Shift = shift, From = date }, tx, ct));
        foreach (var employee in affected) await ValidateBoundaryWindowsAsync(c, tx, employee, ct);
        var result = await ShiftAsync(c, tx, shift, ct); await AuditAsync(c, tx, me.Id, shift, id.HasValue ? "shift.revised" : "shift.created", before, result, ct); await tx.CommitAsync(ct); return result;
    }

    private async Task<ShiftItem> ShiftAsync(SqlConnection c, DbTransaction tx, Guid shift, CancellationToken ct)
    {
        var row = await c.QuerySingleAsync<ShiftRow>(Cmd("SELECT Id,Code,Name,Version FROM scheduling.WorkShifts WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = shift }, tx, ct));
        var revisions = await c.QueryAsync<RevisionRow>(Cmd("SELECT Id,ShiftId,Name,EffectiveFrom,TimeZoneId,StartTime,EndTime,WorkingDaysMask,GraceMinutes,FullDayMinutes,HalfDayMinutes,OvertimeEligible,OptionalHolidayQuota,IsActive FROM scheduling.ShiftRevisions WHERE OrganizationId=@Org AND ShiftId=@Id ORDER BY EffectiveFrom,Id;", new { Org, Id = shift }, tx, ct));
        return row.Item(revisions);
    }

    public async Task<ShiftAssignmentItem> AssignAsync(MeResponse me, Guid employee, AssignmentInput input, CancellationToken ct)
    {
        RequireManage(me); var from = Date(input.EffectiveFrom); var to = input.EffectiveTo is null ? (DateTime?)null : Date(input.EffectiveTo); if (to <= from) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        var profile = await EmployeeAsync(c, tx, employee, ct);
        if (profile.Status != "Active" || from < profile.JoiningDate || (profile.LeavingDate is { } left && (!to.HasValue || to.Value.AddDays(-1) > left))) throw PeopleFailure.Conflict("Use an effective interval inside the employee's active employment dates.");
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM scheduling.EmployeeShiftAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND (@To IS NULL OR EffectiveFrom<@To) AND (EffectiveTo IS NULL OR EffectiveTo>@From);", new { Org, Employee = employee, From = from, To = to }, tx, ct)) != 0) throw PeopleFailure.Conflict("The shift assignment overlaps an existing effective interval. End the previous assignment first.");
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM scheduling.WorkShifts WHERE OrganizationId=@Org AND Id=@Shift;", new { Org, Shift = input.ShiftId }, tx, ct)) != 1) throw PeopleFailure.Missing();
        var id = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("INSERT scheduling.EmployeeShiftAssignments(Id,OrganizationId,EmployeeId,ShiftId,EffectiveFrom,EffectiveTo,CreatedByUserId) VALUES(@Id,@Org,@Employee,@Shift,@From,@To,@Actor);", new { Id = id, Org, Employee = employee, Shift = input.ShiftId, From = from, To = to, Actor = me.Id }, tx, ct));
        _ = await ResolveScheduleAsync(c, tx, employee, from, ct); await ValidateBoundaryWindowsAsync(c, tx, employee, ct);
        var result = (await AssignmentAsync(c, tx, id, ct)).Item(); await AuditAsync(c, tx, me.Id, id, "shift.assigned", null, result, ct); await tx.CommitAsync(ct); return result;
    }

    public async Task<ShiftAssignmentItem> EndAssignmentAsync(MeResponse me, Guid id, AssignmentEndInput input, CancellationToken ct)
    {
        RequireManage(me); var to = Date(input.EffectiveTo);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        var row = await AssignmentAsync(c, tx, id, ct); Check(row.Version, input.Version);
        if (to <= row.EffectiveFrom || (row.EffectiveTo is { } end && to > end)) throw PeopleFailure.Conflict("The exclusive end must follow the start and cannot extend an existing assignment.");
        if (to == row.EffectiveTo) { await tx.CommitAsync(ct); return row.Item(); }
        await c.ExecuteAsync(Cmd("UPDATE scheduling.EmployeeShiftAssignments SET EffectiveTo=@To WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, To = to }, tx, ct));
        await ValidateBoundaryWindowsAsync(c, tx, row.EmployeeId, ct);
        var result = (await AssignmentAsync(c, tx, id, ct)).Item(); await AuditAsync(c, tx, me.Id, id, "shift.assignment.ended", row.Item(), result, ct); await tx.CommitAsync(ct); return result;
    }

    private async Task<AssignmentRow> AssignmentAsync(SqlConnection c, DbTransaction tx, Guid id, CancellationToken ct) => await c.QuerySingleOrDefaultAsync<AssignmentRow>(Cmd("SELECT a.Id,a.EmployeeId,a.ShiftId,s.Code ShiftCode,s.Name ShiftName,a.EffectiveFrom,a.EffectiveTo,a.Version FROM scheduling.EmployeeShiftAssignments a JOIN scheduling.WorkShifts s ON s.OrganizationId=a.OrganizationId AND s.Id=a.ShiftId WHERE a.OrganizationId=@Org AND a.Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();

    private async Task ValidateBoundaryWindowsAsync(SqlConnection c, DbTransaction tx, Guid employee, CancellationToken ct)
    {
        var assignments = (await c.QueryAsync<AssignmentRow>(Cmd("SELECT Id,EmployeeId,ShiftId,EffectiveFrom,EffectiveTo,Version FROM scheduling.EmployeeShiftAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee;", new { Org, Employee = employee }, tx, ct))).ToArray();
        var revisions = (await c.QueryAsync<RevisionRow>(Cmd("SELECT r.Id,r.ShiftId,r.Name,r.EffectiveFrom,r.TimeZoneId,r.StartTime,r.EndTime,r.WorkingDaysMask,r.GraceMinutes,r.FullDayMinutes,r.HalfDayMinutes,r.OvertimeEligible,r.OptionalHolidayQuota,r.IsActive FROM scheduling.ShiftRevisions r WHERE r.OrganizationId=@Org AND EXISTS(SELECT 1 FROM scheduling.EmployeeShiftAssignments a WHERE a.OrganizationId=r.OrganizationId AND a.ShiftId=r.ShiftId AND a.EmployeeId=@Employee);", new { Org, Employee = employee }, tx, ct))).ToArray();
        var boundaries = assignments.Select(row => row.EffectiveFrom).Concat(assignments.Where(row => row.EffectiveTo.HasValue).Select(row => row.EffectiveTo!.Value))
            .Concat(revisions.Where(revision => assignments.Any(assignment => assignment.ShiftId == revision.ShiftId && assignment.EffectiveFrom <= revision.EffectiveFrom && (assignment.EffectiveTo is null || assignment.EffectiveTo > revision.EffectiveFrom))).Select(row => row.EffectiveFrom)).Distinct();
        foreach (var boundary in boundaries)
        {
            var previous = Window(boundary.AddDays(-1)); var next = Window(boundary);
            if (previous is not null && next is not null && previous.EndUtc > next.StartUtc) throw PeopleFailure.Conflict("Adjacent shift assignments or revisions create overlapping UTC work windows. Choose a non-overlapping transition date or shift.");
        }
        ShiftWindow? Window(DateTime date)
        {
            var matches = assignments.Where(row => row.EffectiveFrom <= date && (row.EffectiveTo is null || row.EffectiveTo > date)).ToArray();
            if (matches.Length == 0) return null;
            if (matches.Length > 1) throw PeopleFailure.Conflict("Shift assignment intervals overlap.");
            var revision = revisions.Where(row => row.ShiftId == matches[0].ShiftId && row.EffectiveFrom <= date).OrderByDescending(row => row.EffectiveFrom).FirstOrDefault();
            if (revision is null || !revision.IsActive) return null;
            try { return ShiftWindow.ForDate(DateOnly.FromDateTime(date), TimeOnly.FromTimeSpan(revision.StartTime), TimeOnly.FromTimeSpan(revision.EndTime), revision.TimeZoneId); }
            catch (Exception error) when (error is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException) { throw PeopleFailure.Conflict("A shift transition contains an ambiguous or nonexistent local endpoint. HR must resolve its timezone policy."); }
        }
    }
}
