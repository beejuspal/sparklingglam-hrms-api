namespace HRMS.Api.Features.Scheduling;

public sealed record ShiftInput(string Code, string Name, string EffectiveFrom, string TimeZoneId, string StartTime, string EndTime, int[] WorkingDays,
    int GraceMinutes, int FullDayMinutes, int HalfDayMinutes, bool OvertimeEligible, int OptionalHolidayQuota, bool IsActive, string? Version = null);
public sealed record ShiftRevisionItem(Guid Id, string EffectiveFrom, string TimeZoneId, string StartTime, string EndTime, int[] WorkingDays,
    int GraceMinutes, int FullDayMinutes, int HalfDayMinutes, bool OvertimeEligible, int OptionalHolidayQuota, bool IsActive);
public sealed record ShiftItem(Guid Id, string Code, string Name, string Version, ShiftRevisionItem[] Revisions);
public sealed record AssignmentInput(Guid ShiftId, string EffectiveFrom, string? EffectiveTo);
public sealed record AssignmentEndInput(string Version, string EffectiveTo);
public sealed record ShiftAssignmentItem(Guid Id, Guid EmployeeId, Guid ShiftId, string ShiftCode, string ShiftName, string EffectiveFrom, string? EffectiveTo, string Version);
public sealed record HolidayInput(string Name, string Date, string Description, string Type, bool IsPaid, bool IsActive, string Recurrence, Guid? DepartmentId = null, Guid? WorkLocationId = null, string? Version = null);
public sealed record HolidayItem(Guid Id, string Name, string Date, string Description, string Type, bool IsPaid, bool IsActive, string Recurrence, Guid? DepartmentId, Guid? WorkLocationId, string Version);
public sealed record SpecialDayInput(string Date, Guid? EmployeeId, bool IsPaid, string Reason, bool IsActive, string? Version = null);
public sealed record SpecialDayItem(Guid Id, string Date, Guid? EmployeeId, bool IsPaid, string Reason, bool IsActive, string Version);
public sealed record PeriodInput(string Kind, string Name, string From, string To, string? Version = null);
public sealed record PeriodItem(Guid Id, string Kind, string Name, string From, string To, string Version);
public sealed record OptionalSelectionInput(Guid HolidayId, string Date, Guid PeriodId);
public sealed record OptionalSelectionCancellation(string Version);
public sealed record OptionalSelectionItem(Guid Id, Guid HolidayId, string Date, Guid PeriodId, string Status, string Version);
public sealed record OptionalHolidayCandidate(Guid Id, string Name, bool IsPaid);
public sealed record CalendarDayItem(string Date, Guid? ShiftRevisionId, string? ShiftName, string TimeZoneId, string Kind, bool? IsPaid,
    Guid[] HolidayIds, string[] HolidayNames, Guid[] SelectedOptionalHolidayIds, int OptionalHolidayQuota, string? Detail, OptionalHolidayCandidate[] OptionalHolidays);
public sealed record CalendarEmployeeItem(Guid Id, string EmployeeCode, string FullName, string WorkEmail, string Status);
public sealed record EmployeeCalendar(Guid EmployeeId, string From, string To, CalendarDayItem[] Days, CalendarEmployeeItem Employee);
public sealed record ResolvedShift(Guid ShiftId, Guid ShiftRevisionId, string Code, string Name, string TimeZoneId, TimeOnly StartTime, TimeOnly EndTime,
    int[] WorkingDays, int GraceMinutes, int FullDayMinutes, int HalfDayMinutes, bool OvertimeEligible, int OptionalHolidayQuota);
