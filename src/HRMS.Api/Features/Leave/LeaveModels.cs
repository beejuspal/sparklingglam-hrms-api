namespace HRMS.Api.Features.Leave;

public sealed record LeaveQuoteInput(string StartDate, string EndDate, string DayPart, Guid? LeaveTypeId = null);
public sealed record LeaveRequestInput(string StartDate, string EndDate, string DayPart, string Reason, string IdempotencyKey, Guid? AttachmentId = null, Guid? LeaveTypeId = null);
public sealed record LeaveQuoteDay(string Date, string DayPart, decimal RequestedUnits, decimal? WorkingUnits, string CalendarKind);
public sealed record LeaveQuote(Guid EmployeeId, string StartDate, string EndDate, string DayPart, decimal RequestedDays, decimal? WorkingDays, string[] Warnings, LeaveQuoteDay[] Days,
    LeaveBalanceItem[]? Balances = null, bool ExceedsBalance = false);
public sealed record LeaveRequestItem(Guid Id, Guid EmployeeId, string EmployeeCode, string EmployeeName, string StartDate, string EndDate,
    string DayPart, decimal RequestedDays, decimal? WorkingDays, string Reason, string Status, Guid? AssignedApproverUserId, Guid? AttachmentId,
    string Version, DateTime CreatedAtUtc, DateTime? DecisionAtUtc, Guid? DecisionByUserId, string? Remarks, string[] Warnings, Guid? LeaveTypeId, string? LeaveTypeName);
public sealed record LeaveHistoryItem(Guid Id, Guid ActorUserId, string Action, string? Remarks, DateTime CreatedAtUtc);
public sealed record LeaveRequestDetail(LeaveRequestItem Request, LeaveQuoteDay[] Days, LeaveHistoryItem[] History);
public sealed record LeaveRequestPage(LeaveRequestItem[] Items, int Total, int Page, int PageSize);
public sealed record LeaveDecisionInput(string Version, string? Remarks = null);
public sealed record LeaveEvidenceInput(string FileName, string ContentType, string ContentBase64);
public sealed record LeaveEvidenceItem(Guid Id, string FileName, string ContentType, int SizeBytes);
public sealed record LeaveDeliveryItem(Guid Id, string Status, int AttemptCount, string? SafeFailureCode, DateTime? SentAtUtc);
public sealed record ApprovedLeaveDay(string Date, string DayPart, decimal Units, string LeaveTypeName, bool? IsPaid, Guid RequestId);
/// <summary>IsPaid false (Unpaid Leave) means the type does not use the shared pool, is never blocked by it, and is deducted in payroll.</summary>
public sealed record LeaveTypeItem(Guid Id, string Code, string Name, string ExceedPolicy, bool IsActive, bool IsPaid);
/// <summary>One yearly allowance in working days per BS fiscal year, shared by all leave types.</summary>
public sealed record LeaveAllowance(decimal YearlyDays, string Version);
public sealed record LeaveAllowanceUpdate(decimal YearlyDays, string Version);
public sealed record LeaveTypeUsage(Guid? LeaveTypeId, string Name, decimal Used, decimal Pending, bool IsPaid);
/// <summary>Shared pool for one fiscal year. Units are working days. Remaining = Entitlement - Used (approved, any paid type); unpaid leave is listed in ByType but not counted; Pending is shown separately.</summary>
public sealed record LeaveBalanceItem(int FiscalYear, string FiscalYearLabel, decimal Entitlement, decimal Used, decimal Pending, decimal Remaining, LeaveTypeUsage[] ByType);
