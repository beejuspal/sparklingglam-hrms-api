using System.Data.Common;
using Dapper;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Scheduling;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Attendance;

public sealed record AttendanceSchedule(DateTime WorkingDate, string TimeZoneId, Guid? ShiftRevisionId, string? ShiftName,
    string StartTime, string EndTime, DateTime StartUtc, DateTime EndUtc);

/// <summary>Resolves configured shifts for new records; realized attendance keeps its captured window.</summary>
public sealed class AttendanceScheduleResolver(SchedulingService scheduling, IOptions<BasicAttendanceOptions> fallback)
{
    public async Task<AttendanceSchedule> ForDateAsync(SqlConnection connection, DbTransaction transaction, Guid employee, DateTime workingDate, string organizationZone, CancellationToken ct)
    {
        var shift = await scheduling.ResolveScheduleAsync(connection, transaction, employee, workingDate.Date, ct);
        var zone = shift?.TimeZoneId ?? organizationZone;
        var start = shift?.StartTime ?? TimeOnly.ParseExact(fallback.Value.OfficeStartTime, "HH:mm", global::System.Globalization.CultureInfo.InvariantCulture);
        var end = shift?.EndTime ?? TimeOnly.ParseExact(fallback.Value.OfficeEndTime, "HH:mm", global::System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var window = ShiftWindow.ForDate(DateOnly.FromDateTime(workingDate), start, end, zone);
            return new(workingDate.Date, zone, shift?.ShiftRevisionId, shift?.Name, start.ToString("HH:mm"), end.ToString("HH:mm"), window.StartUtc, window.EndUtc);
        }
        catch (Exception error) when (error is ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
        { throw PeopleFailure.Conflict("The assigned shift has an unavailable or ambiguous timezone window. Ask HR to review it."); }
    }

    /// <summary>A weekly day off in the employee's work calendar: paid without attendance, so there is nothing to clock.
    /// A special working day or a day with no configured shift is not a weekly off.</summary>
    public async Task<bool> IsWeeklyOffAsync(SqlConnection connection, DbTransaction transaction, Guid employee, DateTime date, CancellationToken ct) =>
        (await scheduling.ResolveCalendarAsync(connection, transaction, employee, date, date, ct)).Days.Any(day => day.Kind == "WeeklyOff");

    public async Task<AttendanceSchedule> ForCheckInAsync(SqlConnection connection, DbTransaction transaction, Guid employee, DateTime now, string organizationZone, CancellationToken ct)
    {
        var today = LocalDate(now, organizationZone);
        var schedule = await ForDateAsync(connection, transaction, employee, today, organizationZone, ct);
        var shiftToday = LocalDate(now, schedule.TimeZoneId);
        if (shiftToday != today)
        {
            schedule = await ForDateAsync(connection, transaction, employee, shiftToday, organizationZone, ct);
            if (LocalDate(now, schedule.TimeZoneId) != shiftToday)
                throw PeopleFailure.Conflict("A shift timezone changes the working date ambiguously. Ask HR to review its effective assignment.");
        }
        if (now < schedule.StartUtc)
        {
            var previous = await ForDateAsync(connection, transaction, employee, schedule.WorkingDate.AddDays(-1), organizationZone, ct);
            if (previous.ShiftRevisionId.HasValue && previous.EndUtc > now && now >= previous.StartUtc)
                return previous;
        }
        return schedule;
    }

    internal AttendanceSchedule FromRecord(AttendanceRecordRow record)
    {
        var date = record.WorkingDate.Date;
        var start = record.ScheduledStartUtc ?? fallback.Value.StartUtc(date, record.TimeZoneId);
        var end = record.ScheduledEndUtc ?? fallback.Value.EndUtc(date, record.TimeZoneId);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(record.TimeZoneId);
        var localStart = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(start, DateTimeKind.Utc), zone);
        var localEnd = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(end, DateTimeKind.Utc), zone);
        return new(date, record.TimeZoneId, record.ShiftRevisionId, record.ShiftName,
            localStart.ToString("HH:mm"), localEnd.ToString("HH:mm"), DateTime.SpecifyKind(start, DateTimeKind.Utc), DateTime.SpecifyKind(end, DateTimeKind.Utc));
    }

    /// <summary>Self-service check-out closes this long after the working day's end time.</summary>
    public TimeSpan CheckOutGrace => TimeSpan.FromMinutes(fallback.Value.CheckOutGraceMinutes);

    /// <summary>Record completeness: Open while a session awaits check-out, MissedCheckOut once a session passed its check-out deadline unresolved.</summary>
    public const string CompletenessSql = """
        CASE WHEN EXISTS(SELECT 1 FROM attendance.AttendanceSessions s WHERE s.OrganizationId=@Org AND s.AttendanceRecordId=@Record AND s.CheckOutAtUtc IS NULL AND s.MissedCheckOutAtUtc IS NULL) THEN 'Open'
             WHEN EXISTS(SELECT 1 FROM attendance.AttendanceSessions s WHERE s.OrganizationId=@Org AND s.AttendanceRecordId=@Record AND s.CheckOutAtUtc IS NULL) THEN 'MissedCheckOut'
             ELSE 'Complete' END
        """;

    /// <summary>
    /// Closes the employee's open session as a missed check-out once its working day's end time plus the
    /// grace period has passed. The day then counts as absent until an attendance correction is approved.
    /// Callers must hold the employee's attendance gate. Returns true when a session was marked.
    /// </summary>
    public async Task<bool> MarkMissedCheckOutAsync(SqlConnection connection, DbTransaction transaction, Guid organization, Guid employee, DateTime now, CancellationToken ct)
    {
        var open = await connection.QuerySingleOrDefaultAsync<OpenSession>(new CommandDefinition(
            "SELECT Id,AttendanceRecordId FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee AND CheckOutAtUtc IS NULL AND MissedCheckOutAtUtc IS NULL;",
            new { Org = organization, Employee = employee }, transaction, commandTimeout: 15, cancellationToken: ct));
        if (open is null) return false;
        var record = await connection.QuerySingleAsync<AttendanceRecordRow>(new CommandDefinition(
            "SELECT Id,EmployeeId,WorkingDate,TimeZoneId,ShiftRevisionId,ShiftName,ScheduledStartUtc,ScheduledEndUtc FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND Id=@Record;",
            new { Org = organization, Record = open.AttendanceRecordId }, transaction, commandTimeout: 15, cancellationToken: ct));
        var deadline = FromRecord(record).EndUtc + CheckOutGrace;
        if (now <= deadline) return false;
        await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE attendance.AttendanceSessions SET MissedCheckOutAtUtc=@Deadline WHERE OrganizationId=@Org AND Id=@Session;
            UPDATE attendance.AttendanceRecords SET Completeness={CompletenessSql},UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Record;
            """, new { Org = organization, Session = open.Id, Record = open.AttendanceRecordId, Deadline = deadline, Now = now }, transaction, commandTimeout: 15, cancellationToken: ct));
        return true;
    }
    private sealed class OpenSession { public Guid Id { get; set; } public Guid AttendanceRecordId { get; set; } }

    private static DateTime LocalDate(DateTime utc, string zone) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(zone)).Date;
}
