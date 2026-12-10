using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Attendance;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Attendance;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.AttendanceCorrections;

public sealed partial class CorrectionService(SqlConnectionFactory connections, IOptions<AuthOptions> auth,
    IOptions<AttendanceCorrectionOptions> policy, TimeProvider clock, AttendanceScheduleResolver schedules)
{
    private Guid Org => auth.Value.OrganizationId;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static readonly string[] Types = ["MissingCheckIn", "MissingCheckOut", "MissingFullDay", "IncorrectCheckIn", "IncorrectCheckOut", "TechnicalIssue", "Other", "EarlyCheckOut"];
    private static readonly string Columns = string.Join(',', "Id,EmployeeId,WorkingDate,SessionId,Type,IssueKey,RequestedInUtc,RequestedOutUtc,Reason,Status,AssignedApproverUserId,ApproverAssignmentId,IsDelegated,OriginalRecordId,OriginalRecordVersion,OriginalSessionVersion,OriginalValuesJson,AppliedSessionId,Revision,DecisionAtUtc,DecisionByUserId,Remarks,FinalActionVersion,CreatedAtUtc,Version".Split(',').Select(column => "r." + column))
        + ",e.EmployeeCode,e.FirstName+' '+e.LastName AS EmployeeName";
    private const string EmployeeJoin = "attendance.CorrectionRequests r JOIN people.Employees e ON e.OrganizationId=r.OrganizationId AND e.Id=r.EmployeeId";
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 15, cancellationToken: ct);
    private static bool Can(MeResponse me, string permission) => me.Permissions.Contains(permission, StringComparer.Ordinal);
    private static string Text(string? value, bool required = true)
    {
        var text = value?.Trim() ?? "";
        if ((required && text.Length == 0) || text.Length > 2000 || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))) throw PeopleFailure.Invalid();
        return text;
    }
    private static byte[] Version(string? value)
    {
        var bytes = new byte[8];
        if (value is null || value.Length != 12 || !Convert.TryFromBase64String(value, bytes, out var count) || count != 8) throw PeopleFailure.Invalid();
        return bytes;
    }
    private static void Check(CorrectionRow row, string version) { if (!row.Version.AsSpan().SequenceEqual(Version(version))) throw PeopleFailure.Stale(); }
    private static DateTime Date(string? value) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 1900 and <= 9998 ? date : throw PeopleFailure.Invalid();
    private static DateTime? Instant(string? value)
    {
        if (value is null) return null;
        // An explicit UTC marker or offset is mandatory; no server/browser-local guessing.
        if (value.Length > 40 || !(value.EndsWith('Z') || (value.Length >= 6 && value[^3] == ':' && value[^6] is '+' or '-')) ||
            !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant)) throw PeopleFailure.Invalid();
        return instant.UtcDateTime;
    }
    private void RequirePolicy()
    {
        if (!policy.Value.IsValid()) throw PeopleFailure.Conflict("An approved correction deadline and maximum session duration must be configured before submitting or approving corrections.");
    }
    private Task<CorrectionRow?> FindAsync(SqlConnection c, Guid id, DbTransaction? tx, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<CorrectionRow>(Cmd($"SELECT {Columns} FROM {EmployeeJoin} WHERE r.OrganizationId=@Org AND r.Id=@Id;", new { Org, Id = id }, tx, ct));
    private static bool Readable(MeResponse me, CorrectionRow row) => Can(me, "attendance.correction.manage") ||
        (Can(me, "attendance.correction.create") && me.EmployeeId == row.EmployeeId) || (Can(me, "attendance.correction.approve") && me.Id == row.AssignedApproverUserId);
    private static void RequireOwn(MeResponse me, CorrectionRow row)
    {
        if (me.EmployeeId != row.EmployeeId || !Can(me, "attendance.correction.create")) throw PeopleFailure.Missing();
    }
    private async Task<CorrectionRow> LockedAsync(SqlConnection c, DbTransaction tx, Guid id, CancellationToken ct)
    {
        // Discover the scoped employee, then serialize both attendance and correction effects under one gate.
        var employee = await c.QuerySingleOrDefaultAsync<Guid?>(Cmd("SELECT EmployeeId FROM attendance.CorrectionRequests WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
        await SchedulingGate.LockReadAsync(c, tx, Org, ct);
        await AttendanceGate.LockAsync(c, tx, Org, employee, ct);
        await schedules.MarkMissedCheckOutAsync(c, tx, Org, employee, Now, ct);
        return await FindAsync(c, id, tx, ct) ?? throw PeopleFailure.Missing();
    }
    private async Task<EmployeeState> EmployeeAsync(SqlConnection c, DbTransaction? tx, Guid employee, CancellationToken ct)
    {
        return await c.QuerySingleOrDefaultAsync<EmployeeState>(Cmd("""
            SELECT e.UserId,e.Status,e.JoiningDate,e.LeavingDate,o.TimeZoneId
            FROM people.Employees e WITH(UPDLOCK) JOIN org.Organizations o ON o.Id=e.OrganizationId AND o.Status='Active'
            WHERE e.OrganizationId=@Org AND e.Id=@Employee;
            """, new { Org, Employee = employee }, tx, ct)) ?? throw PeopleFailure.Missing();
    }
    private static DateTime LocalDate(DateTime utc, string zone)
    {
        try { return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(zone)).Date; }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw PeopleFailure.Conflict("The organization's timezone must be corrected before using attendance corrections."); }
    }
    private void ValidatePeriod(EmployeeState employee, DateTime workingDate, DateTime start, DateTime? end, bool requireActive = true, bool enforceSubmissionDeadline = true, string? workingZone = null, DateTime? scheduledEndUtc = null)
    {
        RequirePolicy();
        var now = Now; var today = LocalDate(now, employee.TimeZoneId);
        var zone = workingZone ?? employee.TimeZoneId;
        var startDate = LocalDate(start, zone);
        var overnightStart = startDate == workingDate.AddDays(1) && scheduledEndUtc is { } scheduledEnd &&
            LocalDate(scheduledEnd, zone) == startDate && start < scheduledEnd;
        if ((requireActive && employee.Status != "Active") || workingDate < employee.JoiningDate || (employee.LeavingDate is { } left && workingDate > left) ||
            workingDate > LocalDate(now, zone) || (enforceSubmissionDeadline && (today - workingDate).TotalDays > policy.Value.WindowDays) || (startDate != workingDate && !overnightStart) ||
            start > now || (end is { } finish && (finish > now || finish <= start)) || ((end ?? now) - start).TotalHours > policy.Value.MaximumSessionHours)
            throw PeopleFailure.Conflict("Use an eligible employment date within the configured correction deadline, explicit timestamps that have already occurred, and the permitted session duration.");
    }
    private async Task<AttendanceSnapshot> SnapshotAsync(SqlConnection c, DbTransaction tx, Guid employee, DateTime date, Guid? session, CancellationToken ct)
    {
        var record = await c.QuerySingleOrDefaultAsync<RecordState>(Cmd("SELECT Id,Version,TimeZoneId,ScheduledStartUtc,ScheduledEndUtc FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate=@Date;", new { Org, Employee = employee, Date = date }, tx, ct));
        SessionState? target = null;
        if (session.HasValue)
        {
            target = await c.QuerySingleOrDefaultAsync<SessionState>(Cmd("SELECT Id,AttendanceRecordId,CheckInAtUtc,CheckOutAtUtc,MissedCheckOutAtUtc,Version FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee AND Id=@Session;", new { Org, Employee = employee, Session = session }, tx, ct));
            if (target is null || record is null || target.AttendanceRecordId != record.Id) throw PeopleFailure.Missing();
        }
        var breaks = target is null ? [] : (await c.QueryAsync<BreakSnapshot>(Cmd("SELECT Id,StartAtUtc,EndAtUtc FROM attendance.AttendanceBreaks WHERE OrganizationId=@Org AND AttendanceSessionId=@Session ORDER BY StartAtUtc,Id;", new { Org, Session = target.Id }, tx, ct))).ToArray();
        var values = new
        {
            recordId = record?.Id,
            timeZoneId = record?.TimeZoneId,
            sessionId = target?.Id,
            checkInAtUtc = target is null ? (DateTime?)null : DateTime.SpecifyKind(target.CheckInAtUtc, DateTimeKind.Utc),
            checkOutAtUtc = target?.CheckOutAtUtc is { } end ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : (DateTime?)null,
            breaks = breaks.Select(item => new { item.Id, StartAtUtc = DateTime.SpecifyKind(item.StartAtUtc, DateTimeKind.Utc), EndAtUtc = item.EndAtUtc is { } finished ? DateTime.SpecifyKind(finished, DateTimeKind.Utc) : (DateTime?)null }).ToArray()
        };
        return new(record, target, JsonSerializer.Serialize(values));
    }
    private static (DateTime Start, DateTime? End) Proposal(string type, Guid? sessionId, DateTime? start, DateTime? end, SessionState? session)
    {
        if (!Types.Contains(type, StringComparer.Ordinal)) throw PeopleFailure.Invalid();
        if (type == "EarlyCheckOut")
        {
            if (session is null || session.CheckOutAtUtc.HasValue || end.HasValue || (start.HasValue && start.Value != session.CheckInAtUtc)) throw PeopleFailure.Invalid();
            return (session.CheckInAtUtc, null);
        }
        if (type == "MissingFullDay" && (sessionId.HasValue || !start.HasValue || !end.HasValue)) throw PeopleFailure.Invalid();
        if (type == "MissingCheckIn" && (sessionId.HasValue || !start.HasValue)) throw PeopleFailure.Invalid();
        // A missing check-out is only for a day closed as a missed check-out; approval records the day's end time.
        if (type == "MissingCheckOut" && (session is null || session.CheckOutAtUtc.HasValue)) throw PeopleFailure.Invalid();
        if (type == "MissingCheckOut" && session!.MissedCheckOutAtUtc is null)
            throw PeopleFailure.Conflict("This session is still open for check-out. Check out yourself after the end time, or request early checkout.");
        if (type == "MissingCheckOut") return (session!.CheckInAtUtc, null);
        if (type == "IncorrectCheckIn" && (session is null || !start.HasValue)) throw PeopleFailure.Invalid();
        if (type == "IncorrectCheckOut" && (session is null || !end.HasValue)) throw PeopleFailure.Invalid();
        return (start ?? session?.CheckInAtUtc ?? throw PeopleFailure.Invalid(), end ?? session?.CheckOutAtUtc);
    }
    private async Task ValidateWindowAsync(SqlConnection c, DbTransaction tx, Guid employee, Guid? session, DateTime start, DateTime? end, CancellationToken ct)
    {
        if (await c.ExecuteScalarAsync<int>(Cmd("""
            SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee
            AND (@Session IS NULL OR Id<>@Session) AND (@End IS NULL OR CheckInAtUtc<@End) AND (COALESCE(CheckOutAtUtc,MissedCheckOutAtUtc) IS NULL OR COALESCE(CheckOutAtUtc,MissedCheckOutAtUtc)>@Start);
            """, new { Org, Employee = employee, Session = session, Start = start, End = end }, tx, ct)) != 0)
            throw PeopleFailure.Conflict("The requested session overlaps another attendance session.");
        if (session.HasValue && await c.ExecuteScalarAsync<int>(Cmd("""
            SELECT COUNT(*) FROM attendance.AttendanceBreaks WHERE OrganizationId=@Org AND AttendanceSessionId=@Session
            AND (StartAtUtc<@Start OR (@End IS NOT NULL AND (StartAtUtc>=@End OR EndAtUtc>@End)));
            """, new { Org, Session = session, Start = start, End = end }, tx, ct)) != 0)
            throw PeopleFailure.Conflict("The requested window would put an existing break outside its attendance session.");
    }
    private async Task<bool> ApproverEligibleAsync(SqlConnection c, DbTransaction tx, Guid user, DateTime today, CancellationToken ct) =>
        await c.ExecuteScalarAsync<int>(Cmd("""
            SELECT COUNT(*) FROM auth.Users u JOIN org.Organizations o ON o.Id=u.OrganizationId AND o.Status='Active'
            WHERE u.OrganizationId=@Org AND u.Id=@User AND u.Status='Active' AND u.IsEmploymentEligible=1
            AND (u.EmployeeId IS NULL OR EXISTS(SELECT 1 FROM people.Employees e WHERE e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
                AND e.Status='Active' AND e.JoiningDate<=@Today AND (e.LeavingDate IS NULL OR e.LeavingDate>=@Today)))
            AND EXISTS(SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code='attendance.correction.approve');
            """, new { Org, User = user, Today = today }, tx, ct)) == 1;
    private async Task<ApproverState> ResolveApproverAsync(SqlConnection c, DbTransaction tx, Guid employee, Guid? employeeUser, DateTime date, string zone, CancellationToken ct)
    {
        var candidates = (await c.QueryAsync<ApproverState>(Cmd("SELECT Id,ApproverUserId FROM people.ApprovalAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND RequestKind='AttendanceCorrection' AND EffectiveFrom<=@Date AND (EffectiveTo IS NULL OR EffectiveTo>@Date);", new { Org, Employee = employee, Date = date }, tx, ct))).ToArray();
        if (candidates.Length != 1 || candidates[0].ApproverUserId == employeeUser || !await ApproverEligibleAsync(c, tx, candidates[0].ApproverUserId, LocalDate(Now, zone), ct))
            throw PeopleFailure.Conflict("An eligible, authorized approver other than the employee must be assigned for this working date.");
        return candidates[0];
    }
    private async Task RequireApproverAsync(SqlConnection c, DbTransaction tx, MeResponse me, CorrectionRow row, EmployeeState employee, CancellationToken ct)
    {
        if (!Can(me, "attendance.correction.approve") || me.Id != row.AssignedApproverUserId || employee.UserId == me.Id || me.EmployeeId == row.EmployeeId)
            throw new PeopleFailure("forbidden", 403, "Only the assigned approver can decide this request; self-approval is forbidden.");
        if (!await ApproverEligibleAsync(c, tx, me.Id, LocalDate(Now, employee.TimeZoneId), ct)) throw new PeopleFailure("forbidden", 403, "The assigned approver is no longer eligible.");
        if (!row.IsDelegated && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM people.ApprovalAssignments WHERE OrganizationId=@Org AND Id=@Assignment AND EmployeeId=@Employee AND ApproverUserId=@User AND RequestKind='AttendanceCorrection' AND EffectiveFrom<=@Date AND (EffectiveTo IS NULL OR EffectiveTo>@Date);", new { Org, Assignment = row.ApproverAssignmentId, Employee = row.EmployeeId, User = me.Id, Date = row.WorkingDate }, tx, ct)) != 1)
            throw PeopleFailure.Conflict("The approver assignment changed. HR must explicitly reassign this request before a decision.");
    }
    private Task HistoryAsync(SqlConnection c, DbTransaction tx, Guid request, Guid actor, string action, string? remarks, object? original, object? updated, CancellationToken ct) =>
        c.ExecuteAsync(Cmd("INSERT attendance.CorrectionHistory(Id,OrganizationId,RequestId,ActorUserId,Action,Remarks,OriginalValuesJson,NewValuesJson) VALUES(NEWID(),@Org,@Request,@Actor,@Action,@Remarks,@Original,@Updated);", new { Org, Request = request, Actor = actor, Action = action, Remarks = remarks, Original = original is null ? null : JsonSerializer.Serialize(original), Updated = updated is null ? null : JsonSerializer.Serialize(updated) }, tx, ct));

    public async Task<CorrectionPage> ListAsync(MeResponse me, string scope, string? status, int page, int size, CancellationToken ct)
    {
        if (page is < 1 or > 100000 || size is < 1 or > 100 || (status is not null && status is not ("Pending" or "MoreInformationRequired" or "Approved" or "Rejected" or "Cancelled"))) throw PeopleFailure.Invalid();
        var predicate = scope switch
        {
            "all" when Can(me, "attendance.correction.manage") => "1=1",
            "assigned" when Can(me, "attendance.correction.approve") => "AssignedApproverUserId=@User",
            "own" when Can(me, "attendance.correction.create") && me.EmployeeId.HasValue => "EmployeeId=@Employee",
            _ => throw new PeopleFailure("forbidden", 403, "You do not have permission for this correction inbox.")
        };
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(global::System.Data.IsolationLevel.Serializable, ct);
        var args = new { Org, User = me.Id, Employee = me.EmployeeId, Status = status, Skip = (page - 1) * size, Size = size };
        var count = await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM attendance.CorrectionRequests WHERE OrganizationId=@Org AND ({predicate}) AND (@Status IS NULL OR Status=@Status);", args, tx, ct));
        var rows = await c.QueryAsync<CorrectionRow>(Cmd($"SELECT {Columns} FROM {EmployeeJoin} WHERE r.OrganizationId=@Org AND ({predicate}) AND (@Status IS NULL OR r.Status=@Status) ORDER BY r.CreatedAtUtc DESC,r.Id OFFSET @Skip ROWS FETCH NEXT @Size ROWS ONLY;", args, tx, ct));
        await tx.CommitAsync(ct); return new(rows.Select(row => row.Item()).ToArray(), count, page, size);
    }
    public async Task<CorrectionDetail> GetAsync(MeResponse me, Guid id, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var row = await LockedAsync(c, tx, id, ct); if (!Readable(me, row)) throw PeopleFailure.Missing();
        var history = (await c.QueryAsync<CorrectionHistoryItem>(Cmd("SELECT Id,ActorUserId,Action,Remarks,OriginalValuesJson,NewValuesJson,CreatedAtUtc FROM attendance.CorrectionHistory WHERE OrganizationId=@Org AND RequestId=@Id ORDER BY CreatedAtUtc,Id;", new { Org, Id = id }, tx, ct))).ToArray();
        await tx.CommitAsync(ct);
        return new(row.Item(), history.Select(item => item with { CreatedAtUtc = DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc) }).ToArray(), row.OriginalValuesJson);
    }
    public async Task<CorrectionItem> CreateAsync(MeResponse me, CorrectionInput input, CancellationToken ct)
    {
        if (!Can(me, "attendance.correction.create") || me.EmployeeId is not { } employee) throw new PeopleFailure("forbidden", 403, "A linked employee with correction permission is required.");
        var date = Date(input.WorkingDate); var reason = Text(input.Reason);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockReadAsync(c, tx, Org, ct); await AttendanceGate.LockAsync(c, tx, Org, employee, ct);
        await schedules.MarkMissedCheckOutAsync(c, tx, Org, employee, Now, ct);
        var profile = await EmployeeAsync(c, tx, employee, ct); var original = await SnapshotAsync(c, tx, employee, date, input.SessionId, ct);
        var proposed = Proposal(input.Type, input.SessionId, Instant(input.RequestedInUtc), Instant(input.RequestedOutUtc), original.Session);
        if (input.Type == "EarlyCheckOut") proposed = (proposed.Start, Now);
        if (input.Type == "MissingCheckOut") proposed = (proposed.Start, MissedCheckOutEnd(date, original.Record!, original.Session!));
        ValidateEarlyCheckout(input.Type, date, profile, original.Session, original.Record);
        var schedule = original.Record is null ? await schedules.ForDateAsync(c, tx, employee, date, profile.TimeZoneId, ct) : null;
        var workingZone = original.Record?.TimeZoneId ?? schedule!.TimeZoneId;
        ValidatePeriod(profile, date, proposed.Start, proposed.End, workingZone: workingZone, scheduledEndUtc: original.Record?.ScheduledEndUtc ?? schedule?.EndUtc); await ValidateWindowAsync(c, tx, employee, input.SessionId, proposed.Start, proposed.End, ct);
        if (input.Type == "MissingFullDay" && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee AND AttendanceRecordId=@Record;", new { Org, Employee = employee, Record = original.Record?.Id }, tx, ct)) > 0) throw PeopleFailure.Conflict("This date already has attendance sessions; correct the affected session instead.");
        var approver = await ResolveApproverAsync(c, tx, employee, profile.UserId, date, profile.TimeZoneId, ct);
        var issue = input.SessionId is { } session ? $"{session:N}:{(input.Type.EndsWith("CheckIn", StringComparison.Ordinal) ? "IN" : input.Type.EndsWith("CheckOut", StringComparison.Ordinal) ? "OUT" : "WINDOW")}" : "NEW";
        var id = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("""
            INSERT attendance.CorrectionRequests(Id,OrganizationId,EmployeeId,WorkingDate,SessionId,Type,IssueKey,RequestedInUtc,RequestedOutUtc,Reason,Status,IsOpen,
                AssignedApproverUserId,ApproverAssignmentId,OriginalRecordId,OriginalRecordVersion,OriginalSessionVersion,OriginalValuesJson)
            VALUES(@Id,@Org,@Employee,@Date,@Session,@Type,@Issue,@Start,@End,@Reason,'Pending',1,@Approver,@Assignment,@Record,@RecordVersion,@SessionVersion,@Original);
            """, new { Id = id, Org, Employee = employee, Date = date, Session = input.SessionId, input.Type, Issue = issue, Start = proposed.Start, End = proposed.End, Reason = reason, Approver = approver.ApproverUserId, Assignment = approver.Id, Record = original.Record?.Id, RecordVersion = original.Record?.Version, SessionVersion = original.Session?.Version, Original = original.Json }, tx, ct));
        var result = (await FindAsync(c, id, tx, ct))!;
        await HistoryAsync(c, tx, id, me.Id, "Submitted", null, null, result.Item(), ct); await tx.CommitAsync(ct); return result.Item();
    }

    /// <summary>An approved missing check-out records the working day's scheduled end time (or the missed deadline if check-in came after it).</summary>
    private DateTime MissedCheckOutEnd(DateTime date, RecordState record, SessionState session)
    {
        var end = schedules.FromRecord(new AttendanceRecordRow { WorkingDate = date, TimeZoneId = record.TimeZoneId, ScheduledStartUtc = record.ScheduledStartUtc, ScheduledEndUtc = record.ScheduledEndUtc }).EndUtc;
        return end > session.CheckInAtUtc ? end : session.MissedCheckOutAtUtc ?? end;
    }

    private void ValidateEarlyCheckout(string type, DateTime date, EmployeeState employee, SessionState? session, RecordState? record)
    {
        var zone = record?.TimeZoneId ?? employee.TimeZoneId;
        var today = LocalDate(Now, zone);
        var overnight = date == today.AddDays(-1) && record?.ScheduledEndUtc is { } end && LocalDate(end, zone) == today;
        if (type == "EarlyCheckOut" && (session is null || session.CheckOutAtUtc.HasValue || employee.Status != "Active" || (date != today && !overnight)))
            throw PeopleFailure.Conflict("Early checkout approval requires an active employee and a current working-date open attendance session.");
    }

    private sealed class EmployeeState
    {
        public Guid? UserId { get; set; }
        public string Status { get; set; } = "";
        public DateTime JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
        public string TimeZoneId { get; set; } = "";
    }
    private sealed class RecordState { public Guid Id { get; set; } public byte[] Version { get; set; } = []; public string TimeZoneId { get; set; } = ""; public DateTime? ScheduledStartUtc { get; set; } public DateTime? ScheduledEndUtc { get; set; } }
    private sealed class SessionState
    {
        public Guid Id { get; set; }
        public Guid AttendanceRecordId { get; set; }
        public DateTime CheckInAtUtc { get; set; }
        public DateTime? CheckOutAtUtc { get; set; }
        public DateTime? MissedCheckOutAtUtc { get; set; }
        public byte[] Version { get; set; } = [];
    }
    private sealed record AttendanceSnapshot(RecordState? Record, SessionState? Session, string Json);
    private sealed class BreakSnapshot { public Guid Id { get; set; } public DateTime StartAtUtc { get; set; } public DateTime? EndAtUtc { get; set; } }
    private sealed class ApproverState { public Guid Id { get; set; } public Guid ApproverUserId { get; set; } }
}
