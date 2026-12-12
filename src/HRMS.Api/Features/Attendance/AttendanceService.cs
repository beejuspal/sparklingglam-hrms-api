using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Attendance;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Attendance;

public sealed class BasicAttendanceOptions
{
    public string OfficeStartTime { get; set; } = "";
    public string OfficeEndTime { get; set; } = "";
    /// <summary>Minutes after the day's end time during which self-service check-out is still accepted; after that the day counts as absent.</summary>
    public int CheckOutGraceMinutes { get; set; } = 60;
    public bool IsValid() => CheckOutGraceMinutes is >= 0 and <= 720 && TimeOnly.TryParseExact(OfficeStartTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
        && TimeOnly.TryParseExact(OfficeEndTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) && start < end;
    public DateTime StartUtc(DateTime workingDate, string zone) => BoundaryUtc(workingDate, zone, OfficeStartTime);
    public DateTime EndUtc(DateTime workingDate, string zone) => BoundaryUtc(workingDate, zone, OfficeEndTime);
    private static DateTime BoundaryUtc(DateTime workingDate, string zone, string time) => TimeZoneInfo.ConvertTimeToUtc(
        DateTime.SpecifyKind(workingDate.Date.Add(TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture).ToTimeSpan()), DateTimeKind.Unspecified), TimeZoneInfo.FindSystemTimeZoneById(zone));
}

public sealed class AttendanceService(SqlConnectionFactory connections, IOptions<AuthOptions> authentication,
    TimeProvider clock, AttendanceScheduleResolver schedules)
{
    private Guid Org => authentication.Value.OrganizationId;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string RecordColumns = "Id,EmployeeId,WorkingDate,TimeZoneId,Classification,Completeness,Version,ShiftRevisionId,ShiftName,ScheduledStartUtc,ScheduledEndUtc";
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 15, cancellationToken: ct);
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static DateTime Utc(DateTime date) => DateTime.SpecifyKind(date, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? date) => date.HasValue ? Utc(date.Value) : null;
    private static string DateText(DateTime date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static Guid OwnEmployee(MeResponse me) => me.EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required for attendance.");
    private static bool Can(MeResponse me, string permission) => me.Permissions.Contains(permission, StringComparer.Ordinal);
    private static DateTime ParseDate(string? date) => DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
        && parsed.Year is >= 1900 and <= 9998 ? parsed : throw PeopleFailure.Invalid();

    private static DateTime LocalDate(DateTime utc, string zone)
    {
        try { return TimeZoneInfo.ConvertTimeFromUtc(Utc(utc), TimeZoneInfo.FindSystemTimeZoneById(zone)).Date; }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw PeopleFailure.Conflict("The organization timezone is unavailable. Ask an administrator to review it."); }
    }

    private static string LocalTime(DateTime utc, string zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(Utc(utc), TimeZoneInfo.FindSystemTimeZoneById(zone)).ToString("HH:mm", CultureInfo.InvariantCulture);

    private async Task<string> ZoneAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct) =>
        await c.QuerySingleAsync<string>(Cmd("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org }, tx, ct));

    public async Task<AttendanceCurrent> CurrentAsync(MeResponse me, CancellationToken ct)
    {
        var employee = OwnEmployee(me);
        if (!Can(me, "attendance.read.own")) throw new PeopleFailure("forbidden", 403, "You do not have permission for own attendance.");
        await using var c = await connections.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await SchedulingGate.LockReadAsync(c, tx, Org, ct);
        await AttendanceGate.LockAsync(c, tx, Org, employee, ct);
        var now = Now; var zone = await ZoneAsync(c, tx, ct);
        await schedules.MarkMissedCheckOutAsync(c, tx, Org, employee, now, ct);
        var active = await OpenSessionAsync(c, tx, employee, ct);
        AttendanceSchedule schedule; Guid? recordId;
        if (active is not null)
        {
            recordId = active.AttendanceRecordId;
            var row = await c.QuerySingleAsync<AttendanceRecordRow>(Cmd($"SELECT {RecordColumns} FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = recordId }, tx, ct));
            schedule = schedules.FromRecord(row);
        }
        else
        {
            schedule = await schedules.ForCheckInAsync(c, tx, employee, now, zone, ct);
            recordId = await c.QuerySingleOrDefaultAsync<Guid?>(Cmd("SELECT Id FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate=@Date;", new { Org, Employee = employee, Date = schedule.WorkingDate }, tx, ct));
        }
        var record = recordId.HasValue ? (await LoadAsync(c, tx, [recordId.Value], now, ct)).Single() : null;
        var deadline = schedule.EndUtc + schedules.CheckOutGrace;
        var canCheckOut = active is not null && now >= schedule.EndUtc && now <= deadline;
        var request = active is null ? null : await c.QuerySingleOrDefaultAsync<AttendanceEarlyCheckoutRequest>(Cmd("SELECT TOP(1) Id,Status,RequestedOutUtc,Reason FROM attendance.CorrectionRequests WHERE OrganizationId=@Org AND EmployeeId=@Employee AND SessionId=@Session AND Type='EarlyCheckOut' ORDER BY CreatedAtUtc DESC,Id;", new { Org, Employee = employee, Session = active.Id }, tx, ct));
        var weeklyOff = active is null && await schedules.IsWeeklyOffAsync(c, tx, employee, schedule.WorkingDate, ct);
        await tx.CommitAsync(ct);
        return new(record, active?.Id, !weeklyOff && active is null && (record is null || record.Sessions.Length == 0) && now >= schedule.StartUtc && now <= deadline, canCheckOut,
            schedule.StartTime, schedule.EndTime, request is null ? null : request with { RequestedOutUtc = Utc(request.RequestedOutUtc) }, DateText(schedule.WorkingDate), schedule.TimeZoneId, schedule.ShiftName,
            LocalTime(deadline, schedule.TimeZoneId), weeklyOff);
    }

    public async Task<AttendancePage> HistoryAsync(MeResponse me, Guid employee, string? fromText, string? toText, int page, int size, CancellationToken ct)
    {
        if (page is < 1 or > 100000 || size is < 1 or > 100) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct);
        var today = LocalDate(Now, await ZoneAsync(c, null, ct));
        var defaultRange = string.IsNullOrEmpty(fromText) && string.IsNullOrEmpty(toText);
        var from = defaultRange ? today.AddDays(-6) : ParseDate(fromText);
        var to = defaultRange ? today : ParseDate(toText);
        if (to < from || (to - from).TotalDays > 366) throw PeopleFailure.Invalid();
        if (!Can(me, "attendance.read.all") && !(me.EmployeeId == employee && Can(me, "attendance.read.own")))
        {
            if (!Can(me, "attendance.read.team") || me.EmployeeId is null || !await c.ExecuteScalarAsync<bool>(Cmd("SELECT CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND ManagerEmployeeId=@Manager AND EffectiveFrom<=@Today AND (EffectiveTo IS NULL OR EffectiveTo>@Today)) THEN 1 ELSE 0 END);", new { Org, Employee = employee, Manager = me.EmployeeId, Today = today }, null, ct))) throw PeopleFailure.Missing();
        }
        await using var tx = await c.BeginTransactionAsync(global::System.Data.IsolationLevel.Serializable, ct);
        // Readers and writers use the same employee gate before taking record/session locks.
        // Without it, a record-first history read can deadlock with a session-first checkout.
        await SchedulingGate.LockReadAsync(c, tx, Org, ct);
        await AttendanceGate.LockAsync(c, tx, Org, employee, ct);
        await schedules.MarkMissedCheckOutAsync(c, tx, Org, employee, Now, ct);
        var employeeSummary = await c.QuerySingleOrDefaultAsync<AttendanceEmployee>(Cmd("SELECT Id,EmployeeCode,FirstName+' '+LastName AS FullName,WorkEmail,Status FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Org, Employee = employee }, tx, ct)) ?? throw PeopleFailure.Missing();
        var args = new { Org, Employee = employee, From = from, To = to, Skip = (page - 1) * size, Size = size };
        var total = await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate BETWEEN @From AND @To;", args, tx, ct));
        var ids = (await c.QueryAsync<Guid>(Cmd("SELECT Id FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate BETWEEN @From AND @To ORDER BY WorkingDate DESC,Id OFFSET @Skip ROWS FETCH NEXT @Size ROWS ONLY;", args, tx, ct))).ToArray();
        var items = await LoadAsync(c, tx, ids, Now, ct); await tx.CommitAsync(ct);
        return new(items.OrderByDescending(item => item.WorkingDate, StringComparer.Ordinal).ThenBy(item => item.Id).ToArray(), total, page, size, DateText(from), DateText(to), employeeSummary);
    }

    public async Task<AttendanceItem> MutateAsync(MeResponse me, string operation, Guid idempotency, CancellationToken ct)
    {
        var employee = OwnEmployee(me);
        if (!Can(me, "attendance.write.own")) throw new PeopleFailure("forbidden", 403, "You do not have permission to record attendance.");
        if (idempotency == Guid.Empty || operation is not ("check-in" or "check-out")) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await SchedulingGate.LockReadAsync(c, tx, Org, ct);
        await AttendanceGate.LockAsync(c, tx, Org, employee, ct);
        var eligibility = await c.QuerySingleOrDefaultAsync<Eligibility>(Cmd("""
            SELECT u.Status AccountStatus,u.IsEmploymentEligible,e.Status EmploymentStatus,e.JoiningDate,e.LeavingDate,o.Status OrganizationStatus,o.TimeZoneId
            FROM auth.Users u WITH(UPDLOCK) JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
            JOIN org.Organizations o ON o.Id=u.OrganizationId WHERE u.OrganizationId=@Org AND u.Id=@User AND e.Id=@Employee;
            """, new { Org, User = me.Id, Employee = employee }, tx, ct));
        var now = Now;
        if (eligibility is null || eligibility.AccountStatus != "Active" || eligibility.OrganizationStatus != "Active" || !eligibility.IsEmploymentEligible ||
            !EmploymentEligibility.IsEligible(now, eligibility.TimeZoneId, eligibility.EmploymentStatus, eligibility.JoiningDate, eligibility.LeavingDate)) throw new PeopleFailure("ineligible_employee", 403, "This employee is not eligible to record attendance.");
        var replay = await c.QuerySingleOrDefaultAsync<OperationResult>(Cmd("SELECT Operation,ResponseJson FROM attendance.OperationResults WHERE OrganizationId=@Org AND UserId=@User AND IdempotencyKey=@Key;", new { Org, User = me.Id, Key = idempotency }, tx, ct));
        if (replay is not null)
        {
            if (replay.Operation != operation) throw PeopleFailure.Conflict("This request key was already used for another attendance operation.");
            var previous = JsonSerializer.Deserialize<AttendanceItem>(replay.ResponseJson, Json) ?? throw new InvalidOperationException("Stored attendance result is unavailable.");
            await tx.CommitAsync(ct); return previous;
        }
        await schedules.MarkMissedCheckOutAsync(c, tx, Org, employee, now, ct);
        var active = await OpenSessionAsync(c, tx, employee, ct);
        Guid record;
        if (operation == "check-in")
        {
            if (active is not null) throw PeopleFailure.Conflict("You already have an open attendance session. Check out before checking in again.");
            var last = await c.QuerySingleOrDefaultAsync<DateTime?>(Cmd("SELECT MAX(CheckOutAtUtc) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee;", new { Org, Employee = employee }, tx, ct));
            if (last >= now) throw PeopleFailure.Conflict("The server clock has not advanced beyond your last attendance event. Try again shortly.");
            var schedule = await schedules.ForCheckInAsync(c, tx, employee, now, eligibility.TimeZoneId, ct);
            var date = schedule.WorkingDate;
            if (await schedules.IsWeeklyOffAsync(c, tx, employee, date, ct))
                throw PeopleFailure.Conflict("Today is your weekly day off. You do not need to check in; the day is counted as present.");
            if (now < schedule.StartUtc)
                throw PeopleFailure.Conflict("Check-in is available from the effective shift or office start time.");
            if (now > schedule.EndUtc + schedules.CheckOutGrace)
                throw PeopleFailure.Conflict("Check-in for this working day has closed. Request an attendance correction if you worked.");
            var existing = await c.QuerySingleOrDefaultAsync<Guid?>(Cmd("SELECT Id FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate=@Date;", new { Org, Employee = employee, Date = date }, tx, ct));
            if (existing.HasValue && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND AttendanceRecordId=@Record;", new { Org, Record = existing.Value }, tx, ct)) > 0)
                throw PeopleFailure.Conflict("Attendance is already recorded for today. Another check-in after checkout is not allowed; request a correction if needed.");
            record = existing ?? Guid.NewGuid();
            if (!existing.HasValue)
                await c.ExecuteAsync(Cmd("INSERT attendance.AttendanceRecords(Id,OrganizationId,EmployeeId,WorkingDate,TimeZoneId,Classification,Completeness,ShiftRevisionId,ShiftName,ScheduledStartUtc,ScheduledEndUtc) VALUES(@Id,@Org,@Employee,@Date,@Zone,'Unclassified','Open',@Revision,@ShiftName,@Start,@End);", new { Id = record, Org, Employee = employee, Date = date, Zone = schedule.TimeZoneId, Revision = schedule.ShiftRevisionId, schedule.ShiftName, Start = schedule.StartUtc, End = schedule.EndUtc }, tx, ct));
            await c.ExecuteAsync(Cmd("INSERT attendance.AttendanceSessions(Id,OrganizationId,AttendanceRecordId,EmployeeId,CheckInAtUtc,Source) VALUES(NEWID(),@Org,@Record,@Employee,@Now,'SelfService');", new { Org, Record = record, Employee = employee, Now = now }, tx, ct));
        }
        else
        {
            if (active is null)
            {
                var missed = await c.QuerySingleOrDefaultAsync<DateTime?>(Cmd("SELECT TOP(1) MissedCheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee ORDER BY CheckInAtUtc DESC,Id;", new { Org, Employee = employee }, tx, ct));
                if (missed.HasValue)
                {
                    await tx.CommitAsync(ct); // keep the missed check-out mark
                    throw new PeopleFailure("checkout_missed", 409, $"Check-out closed {schedules.CheckOutGrace.TotalMinutes:0} minutes after the end time, so this day is marked absent. Submit a missing check-out correction; if it is approved, check-out is recorded at the day's end time.");
                }
                throw PeopleFailure.Conflict("You do not have an open attendance session.");
            }
            record = active.AttendanceRecordId;
            if (now <= active.CheckInAtUtc) throw PeopleFailure.Conflict("The server clock has not advanced beyond check-in. Try again shortly.");
            var day = await c.QuerySingleAsync<AttendanceRecordRow>(Cmd("SELECT WorkingDate,TimeZoneId,ShiftRevisionId,ShiftName,ScheduledStartUtc,ScheduledEndUtc FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND Id=@Record;", new { Org, Record = record }, tx, ct));
            if (now < schedules.FromRecord(day).EndUtc)
                throw PeopleFailure.Conflict("Submit an early-checkout request with a reason. Its approval records checkout at the request submission time.");
            // Retain historical breaks and close any legacy open break without exposing new break operations.
            await c.ExecuteAsync(Cmd("UPDATE attendance.AttendanceBreaks SET EndAtUtc=@Now WHERE OrganizationId=@Org AND AttendanceSessionId=@Session AND EndAtUtc IS NULL;", new { Org, Session = active.Id, Now = now }, tx, ct));
            await c.ExecuteAsync(Cmd("UPDATE attendance.AttendanceSessions SET CheckOutAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, active.Id, Now = now }, tx, ct));
        }
        await c.ExecuteAsync(Cmd($"""
            UPDATE attendance.AttendanceRecords SET Completeness={AttendanceScheduleResolver.CompletenessSql},UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Record;
            INSERT attendance.AttendanceAuditLogs(Id,OrganizationId,EmployeeId,AttendanceRecordId,ActorUserId,Action) VALUES(NEWID(),@Org,@Employee,@Record,@User,@Action);
            """, new { Org, Record = record, Employee = employee, User = me.Id, Action = operation, Now = now }, tx, ct));
        var result = (await LoadAsync(c, tx, [record], now, ct)).Single();
        await c.ExecuteAsync(Cmd("INSERT attendance.OperationResults(OrganizationId,UserId,IdempotencyKey,Operation,ResponseJson) VALUES(@Org,@User,@Key,@Operation,@Response);", new { Org, User = me.Id, Key = idempotency, Operation = operation, Response = JsonSerializer.Serialize(result, Json) }, tx, ct));
        await tx.CommitAsync(ct); return result;
    }

    private Task<AttendanceSessionRow?> OpenSessionAsync(SqlConnection c, DbTransaction tx, Guid employee, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<AttendanceSessionRow>(Cmd("SELECT Id,AttendanceRecordId,CheckInAtUtc,CheckOutAtUtc,Source,Version FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee AND CheckOutAtUtc IS NULL AND MissedCheckOutAtUtc IS NULL;", new { Org, Employee = employee }, tx, ct));

    private async Task<AttendanceItem[]> LoadAsync(SqlConnection c, DbTransaction tx, Guid[] ids, DateTime now, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var records = (await c.QueryAsync<AttendanceRecordRow>(Cmd($"SELECT {RecordColumns} FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND Id IN @Ids;", new { Org, Ids = ids }, tx, ct))).ToArray();
        var sessions = (await c.QueryAsync<AttendanceSessionRow>(Cmd("SELECT Id,AttendanceRecordId,CheckInAtUtc,CheckOutAtUtc,MissedCheckOutAtUtc,Source,Version FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND AttendanceRecordId IN @Ids ORDER BY CheckInAtUtc,Id;", new { Org, Ids = ids }, tx, ct))).ToArray();
        var sessionIds = sessions.Select(session => session.Id).ToArray();
        var breaks = sessionIds.Length == 0 ? [] : (await c.QueryAsync<AttendanceBreakRow>(Cmd("SELECT b.Id,b.AttendanceSessionId,b.StartAtUtc,b.EndAtUtc FROM attendance.AttendanceBreaks b JOIN attendance.AttendanceSessions s ON s.OrganizationId=b.OrganizationId AND s.Id=b.AttendanceSessionId WHERE b.OrganizationId=@Org AND s.AttendanceRecordId IN @Ids ORDER BY b.StartAtUtc,b.Id;", new { Org, Ids = ids }, tx, ct))).ToArray();
        return records.Select(record =>
        {
            var recordSessions = sessions.Where(session => session.AttendanceRecordId == record.Id).ToArray();
            // A missed check-out counts no worked time: the day is absent until a correction sets the check-out.
            var recordBreaks = breaks.Where(item => recordSessions.Any(session => session.Id == item.AttendanceSessionId && session.MissedCheckOutAtUtc is null)).ToArray();
            var grossTicks = recordSessions.Where(session => session.MissedCheckOutAtUtc is null).Sum(session => Math.Max(0, (session.CheckOutAtUtc ?? now).Ticks - session.CheckInAtUtc.Ticks));
            var breakTicks = recordBreaks.Sum(item => Math.Max(0, (item.EndAtUtc ?? now).Ticks - item.StartAtUtc.Ticks));
            var net = Math.Max(0, grossTicks - breakTicks) / TimeSpan.TicksPerSecond;
            return new AttendanceItem(record.Id, record.EmployeeId, DateText(record.WorkingDate), record.TimeZoneId, record.Classification, record.Completeness,
                net, breakTicks / TimeSpan.TicksPerSecond, Convert.ToBase64String(record.Version), recordSessions.Select(session => new AttendanceSessionItem(session.Id,
                    Utc(session.CheckInAtUtc), Utc(session.CheckOutAtUtc), session.Source, Convert.ToBase64String(session.Version),
                    breaks.Where(item => item.AttendanceSessionId == session.Id).Select(item => new AttendanceBreakItem(item.Id, Utc(item.StartAtUtc), Utc(item.EndAtUtc))).ToArray(), Utc(session.MissedCheckOutAtUtc))).ToArray());
        }).ToArray();
    }
    private sealed class Eligibility
    {
        public string AccountStatus { get; set; } = "";
        public string OrganizationStatus { get; set; } = "";
        public bool IsEmploymentEligible { get; set; }
        public string EmploymentStatus { get; set; } = "";
        public DateTime JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
        public string TimeZoneId { get; set; } = "";
    }
    private sealed record OperationResult(string Operation, string ResponseJson);
}
