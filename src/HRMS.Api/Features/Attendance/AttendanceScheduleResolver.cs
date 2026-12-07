using System.Data.Common;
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

    private static DateTime LocalDate(DateTime utc, string zone) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), TimeZoneInfo.FindSystemTimeZoneById(zone)).Date;
}
