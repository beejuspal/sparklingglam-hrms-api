namespace HRMS.Api.Features.Attendance;

public sealed record AttendanceBreakItem(Guid Id, DateTime StartAtUtc, DateTime? EndAtUtc);
public sealed record AttendanceSessionItem(Guid Id, DateTime CheckInAtUtc, DateTime? CheckOutAtUtc, string Source, string Version, AttendanceBreakItem[] Breaks, DateTime? MissedCheckOutAtUtc = null);
public sealed record AttendanceItem(Guid Id, Guid EmployeeId, string WorkingDate, string TimeZoneId, string Classification, string Completeness,
    long WorkedSeconds, long BreakSeconds, string Version, AttendanceSessionItem[] Sessions);
public sealed record AttendanceEmployee(Guid Id, string EmployeeCode, string FullName, string WorkEmail, string Status);
public sealed record AttendancePage(AttendanceItem[] Items, int Total, int Page, int PageSize, string From, string To, AttendanceEmployee Employee);
public sealed record AttendanceEarlyCheckoutRequest(Guid Id, string Status, DateTime? RequestedOutUtc, string Reason);
public sealed record AttendanceCurrent(AttendanceItem? Record, Guid? OpenSessionId, bool CanCheckIn, bool CanCheckOut, string OfficeStartTime, string OfficeEndTime, AttendanceEarlyCheckoutRequest? EarlyCheckoutRequest, string WorkingDate, string TimeZoneId, string? ShiftName, string CheckOutDeadlineTime = "", bool WeeklyOff = false);

internal sealed class AttendanceRecordRow
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public DateTime WorkingDate { get; set; }
    public string TimeZoneId { get; set; } = "";
    public string Classification { get; set; } = "";
    public string Completeness { get; set; } = "";
    public byte[] Version { get; set; } = [];
    public Guid? ShiftRevisionId { get; set; }
    public string? ShiftName { get; set; }
    public DateTime? ScheduledStartUtc { get; set; }
    public DateTime? ScheduledEndUtc { get; set; }
}
internal sealed class AttendanceSessionRow
{
    public Guid Id { get; set; }
    public Guid AttendanceRecordId { get; set; }
    public DateTime CheckInAtUtc { get; set; }
    public DateTime? CheckOutAtUtc { get; set; }
    public DateTime? MissedCheckOutAtUtc { get; set; }
    public string Source { get; set; } = "";
    public byte[] Version { get; set; } = [];
}
internal sealed class AttendanceBreakRow
{
    public Guid Id { get; set; }
    public Guid AttendanceSessionId { get; set; }
    public DateTime StartAtUtc { get; set; }
    public DateTime? EndAtUtc { get; set; }
}
