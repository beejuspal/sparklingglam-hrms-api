using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Scheduling;

public sealed partial class SchedulingService(SqlConnectionFactory connections, IOptions<AuthOptions> authentication, TimeProvider clock)
{
    private Guid Org => authentication.Value.OrganizationId;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 15, cancellationToken: ct);
    private static bool Can(MeResponse me, string permission) => me.Permissions.Contains(permission, StringComparer.Ordinal);
    private static void RequireManage(MeResponse me) { if (!Can(me, "scheduling.manage")) throw new PeopleFailure("forbidden", 403, "Scheduling management permission is required."); }
    private static void RequireHolidayManage(MeResponse me) { if (!Can(me, "holiday.manage") && !Can(me, "scheduling.manage")) throw new PeopleFailure("forbidden", 403, "Holiday management permission is required."); }
    private static void RequireRead(MeResponse me) { if (!me.Permissions.Any(p => p is "scheduling.manage" or "holiday.manage" or "attendance.read.own" or "attendance.read.team" or "attendance.read.all")) throw new PeopleFailure("forbidden", 403, "You do not have permission to read work calendars."); }
    private static DateTime Date(string? value) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 1900 and <= 9998 ? date : throw PeopleFailure.Invalid();
    private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string? Day(DateTime? value) => value is { } date ? Day(date) : null;
    private static string Text(string? value, int max, bool required = true)
    {
        var text = value?.Trim() ?? "";
        if ((required && text.Length == 0) || text.Length > max || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) throw PeopleFailure.Invalid();
        return text;
    }
    private static string Code(string? value)
    {
        var code = Text(value, 40).ToUpperInvariant();
        if (code.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) throw PeopleFailure.Invalid();
        return code;
    }
    private static TimeOnly Time(string? value) => TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : throw PeopleFailure.Invalid();
    private static string TimeText(TimeSpan value) => TimeOnly.FromTimeSpan(value).ToString("HH:mm", CultureInfo.InvariantCulture);
    private static byte[] Version(string? value)
    {
        var bytes = new byte[8];
        if (value is null || value.Length != 12 || !Convert.TryFromBase64String(value, bytes, out var count) || count != 8) throw PeopleFailure.Invalid();
        return bytes;
    }
    private static void Check(byte[] actual, string? expected) { if (!actual.AsSpan().SequenceEqual(Version(expected))) throw PeopleFailure.Stale(); }
    private static string Version(byte[] value) => Convert.ToBase64String(value);
    private static int[] Days(int mask) => Enumerable.Range(1, 7).Where(day => (mask & (1 << (day - 1))) != 0).ToArray();
    private static int Days(int[]? days)
    {
        if (days is null || days.Length > 7 || days.Any(day => day is < 1 or > 7) || days.Distinct().Count() != days.Length) throw PeopleFailure.Invalid();
        return days.Aggregate(0, (mask, day) => mask | (1 << (day - 1)));
    }
    private async Task<string> ZoneAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct) => await c.QuerySingleAsync<string>(Cmd("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org }, tx, ct));
    private async Task<DateTime> TodayAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct)
    {
        try { return TimeZoneInfo.ConvertTimeFromUtc(Now, TimeZoneInfo.FindSystemTimeZoneById(await ZoneAsync(c, tx, ct))).Date; }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { throw PeopleFailure.Conflict("The organization timezone must be corrected before using work calendars."); }
    }
    private async Task<EmployeeState> EmployeeAsync(SqlConnection c, DbTransaction? tx, Guid employee, CancellationToken ct) => await c.QuerySingleOrDefaultAsync<EmployeeState>(Cmd("SELECT Id,UserId,EmployeeCode,FirstName+' '+LastName FullName,WorkEmail,Status,JoiningDate,LeavingDate FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Org, Employee = employee }, tx, ct)) ?? throw PeopleFailure.Missing();
    private async Task RequireEmployeeReadAsync(SqlConnection c, DbTransaction tx, MeResponse me, Guid employee, CancellationToken ct)
    {
        RequireRead(me);
        if (Can(me, "scheduling.manage") || Can(me, "attendance.read.all") || (me.EmployeeId == employee && Can(me, "attendance.read.own"))) { _ = await EmployeeAsync(c, tx, employee, ct); return; }
        if (Can(me, "attendance.read.team") && me.EmployeeId.HasValue && await c.ExecuteScalarAsync<bool>(Cmd("SELECT CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND ManagerEmployeeId=@Manager AND EffectiveFrom<=@Today AND (EffectiveTo IS NULL OR EffectiveTo>@Today)) THEN 1 ELSE 0 END);", new { Org, Employee = employee, Manager = me.EmployeeId, Today = await TodayAsync(c, tx, ct) }, tx, ct))) return;
        throw PeopleFailure.Missing();
    }
    private Task AuditAsync(SqlConnection c, DbTransaction tx, Guid actor, Guid entity, string action, object? original, object updated, CancellationToken ct) => c.ExecuteAsync(Cmd("INSERT scheduling.ChangeAuditLogs(Id,OrganizationId,ActorUserId,EntityId,Action,OriginalValuesJson,NewValuesJson) VALUES(NEWID(),@Org,@Actor,@Entity,@Action,@Original,@Updated);", new { Org, Actor = actor, Entity = entity, Action = action, Original = original is null ? null : JsonSerializer.Serialize(original), Updated = JsonSerializer.Serialize(updated) }, tx, ct));

    public async Task<ShiftItem[]> ShiftsAsync(MeResponse me, CancellationToken ct)
    {
        RequireRead(me); await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockReadAsync(c, tx, Org, ct);
        var shifts = (await c.QueryAsync<ShiftRow>(Cmd("SELECT Id,Code,Name,Version FROM scheduling.WorkShifts WHERE OrganizationId=@Org ORDER BY Code,Id;", new { Org }, tx, ct))).ToArray();
        var revisions = (await c.QueryAsync<RevisionRow>(Cmd("SELECT Id,ShiftId,Name,EffectiveFrom,TimeZoneId,StartTime,EndTime,WorkingDaysMask,GraceMinutes,FullDayMinutes,HalfDayMinutes,OvertimeEligible,OptionalHolidayQuota,IsActive FROM scheduling.ShiftRevisions WHERE OrganizationId=@Org ORDER BY EffectiveFrom,Id;", new { Org }, tx, ct))).ToArray();
        await tx.CommitAsync(ct); return shifts.Select(shift => shift.Item(revisions.Where(revision => revision.ShiftId == shift.Id))).ToArray();
    }

    public async Task<ShiftAssignmentItem[]> AssignmentsAsync(MeResponse me, Guid employee, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockReadAsync(c, tx, Org, ct); await RequireEmployeeReadAsync(c, tx, me, employee, ct);
        var rows = await c.QueryAsync<AssignmentRow>(Cmd("SELECT a.Id,a.EmployeeId,a.ShiftId,s.Code ShiftCode,s.Name ShiftName,a.EffectiveFrom,a.EffectiveTo,a.Version FROM scheduling.EmployeeShiftAssignments a JOIN scheduling.WorkShifts s ON s.OrganizationId=a.OrganizationId AND s.Id=a.ShiftId WHERE a.OrganizationId=@Org AND a.EmployeeId=@Employee ORDER BY a.EffectiveFrom DESC,a.Id;", new { Org, Employee = employee }, tx, ct));
        await tx.CommitAsync(ct); return rows.Select(row => row.Item()).ToArray();
    }

    /// <summary>The caller takes the shared scheduling gate before an attendance gate when resolving a clock snapshot.</summary>
    public async Task<ResolvedShift?> ResolveScheduleAsync(SqlConnection c, DbTransaction? tx, Guid employee, DateTime workingDate, CancellationToken ct)
    {
        var assignments = (await c.QueryAsync<Guid>(Cmd("SELECT ShiftId FROM scheduling.EmployeeShiftAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND EffectiveFrom<=@Date AND (EffectiveTo IS NULL OR EffectiveTo>@Date);", new { Org, Employee = employee, Date = workingDate.Date }, tx, ct))).ToArray();
        if (assignments.Length == 0) return null;
        if (assignments.Length != 1) throw PeopleFailure.Conflict("Shift assignments overlap for this working date. Ask HR to resolve the schedule.");
        var row = await c.QuerySingleOrDefaultAsync<RevisionRow>(Cmd("SELECT TOP(1) r.Id,r.ShiftId,s.Code,r.Name,r.EffectiveFrom,r.TimeZoneId,r.StartTime,r.EndTime,r.WorkingDaysMask,r.GraceMinutes,r.FullDayMinutes,r.HalfDayMinutes,r.OvertimeEligible,r.OptionalHolidayQuota,r.IsActive FROM scheduling.ShiftRevisions r JOIN scheduling.WorkShifts s ON s.OrganizationId=r.OrganizationId AND s.Id=r.ShiftId WHERE r.OrganizationId=@Org AND r.ShiftId=@Shift AND r.EffectiveFrom<=@Date ORDER BY r.EffectiveFrom DESC;", new { Org, Shift = assignments[0], Date = workingDate.Date }, tx, ct));
        if (row is null || !row.IsActive) throw PeopleFailure.Conflict("The assigned shift has no active revision for this working date. Ask HR to configure it.");
        return row.Resolved();
    }

    internal sealed class EmployeeState { public Guid Id { get; set; } public Guid? UserId { get; set; } public string EmployeeCode { get; set; } = ""; public string FullName { get; set; } = ""; public string WorkEmail { get; set; } = ""; public string Status { get; set; } = ""; public DateTime JoiningDate { get; set; } public DateTime? LeavingDate { get; set; } }
    internal sealed class ShiftRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = ""; public string Name { get; set; } = ""; public byte[] Version { get; set; } = [];
        public ShiftItem Item(IEnumerable<RevisionRow> revisions) => new(Id, Code, Name, SchedulingService.Version(Version), revisions.Select(row => row.Item()).ToArray());
    }
    internal sealed class RevisionRow
    {
        public Guid Id { get; set; }
        public Guid ShiftId { get; set; }
        public string Code { get; set; } = ""; public string Name { get; set; } = ""; public DateTime EffectiveFrom { get; set; }
        public string TimeZoneId { get; set; } = "";
        public TimeSpan StartTime { get; set; }
        public TimeSpan EndTime { get; set; }
        public int WorkingDaysMask { get; set; }
        public int GraceMinutes { get; set; }
        public int FullDayMinutes { get; set; }
        public int HalfDayMinutes { get; set; }
        public bool OvertimeEligible { get; set; }
        public int OptionalHolidayQuota { get; set; }
        public bool IsActive { get; set; }
        public ShiftRevisionItem Item() => new(Id, Day(EffectiveFrom), TimeZoneId, TimeText(StartTime), TimeText(EndTime), Days(WorkingDaysMask), GraceMinutes, FullDayMinutes, HalfDayMinutes, OvertimeEligible, OptionalHolidayQuota, IsActive);
        public ResolvedShift Resolved() => new(ShiftId, Id, Code, Name, TimeZoneId, TimeOnly.FromTimeSpan(StartTime), TimeOnly.FromTimeSpan(EndTime), Days(WorkingDaysMask), GraceMinutes, FullDayMinutes, HalfDayMinutes, OvertimeEligible, OptionalHolidayQuota);
    }
    internal sealed class AssignmentRow
    {
        public Guid Id { get; set; }
        public Guid EmployeeId { get; set; }
        public Guid ShiftId { get; set; }
        public string ShiftCode { get; set; } = ""; public string ShiftName { get; set; } = ""; public DateTime EffectiveFrom { get; set; }
        public DateTime? EffectiveTo { get; set; }
        public byte[] Version { get; set; } = [];
        public ShiftAssignmentItem Item() => new(Id, EmployeeId, ShiftId, ShiftCode, ShiftName, Day(EffectiveFrom), Day(EffectiveTo), SchedulingService.Version(Version));
    }
}
