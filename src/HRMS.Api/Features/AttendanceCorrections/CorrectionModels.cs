namespace HRMS.Api.Features.AttendanceCorrections;

public sealed class AttendanceCorrectionOptions
{
    public int WindowDays { get; set; }
    public int MaximumSessionHours { get; set; }
    public bool IsValid() => WindowDays is >= 1 and <= 365 && MaximumSessionHours is >= 1 and <= 168;
}
public sealed record CorrectionInput(string WorkingDate, Guid? SessionId, string Type, string? RequestedInUtc, string? RequestedOutUtc, string Reason);
public sealed record CorrectionRevision(string Version, string Reason, string? RequestedInUtc, string? RequestedOutUtc);
public sealed record CorrectionDecision(string Version, string? Remarks = null);
public sealed record CorrectionDelegation(string Version, Guid ApproverUserId, string Remarks);
public sealed record CorrectionItem(Guid Id, Guid EmployeeId, string WorkingDate, Guid? SessionId, string Type,
    DateTime RequestedInUtc, DateTime? RequestedOutUtc, string Reason, string Status, Guid AssignedApproverUserId, bool IsDelegated,
    string Version, int Revision, DateTime CreatedAtUtc, DateTime? DecisionAtUtc, Guid? DecisionByUserId, string? Remarks, Guid? AppliedSessionId,
    string EmployeeCode, string EmployeeName);
public sealed record CorrectionPage(CorrectionItem[] Items, int Total, int Page, int PageSize);
public sealed record CorrectionHistoryItem(Guid Id, Guid ActorUserId, string Action, string? Remarks, string? OriginalValuesJson, string? NewValuesJson, DateTime CreatedAtUtc);
public sealed record CorrectionDetail(CorrectionItem Request, CorrectionHistoryItem[] History, string OriginalValuesJson);

internal sealed class CorrectionRow
{
    public Guid Id { get; set; }
    public Guid EmployeeId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string EmployeeName { get; set; } = "";
    public DateTime WorkingDate { get; set; }
    public Guid? SessionId { get; set; }
    public string Type { get; set; } = "";
    public string IssueKey { get; set; } = "";
    public DateTime RequestedInUtc { get; set; }
    public DateTime? RequestedOutUtc { get; set; }
    public string Reason { get; set; } = "";
    public string Status { get; set; } = "";
    public Guid AssignedApproverUserId { get; set; }
    public Guid? ApproverAssignmentId { get; set; }
    public bool IsDelegated { get; set; }
    public Guid? OriginalRecordId { get; set; }
    public byte[]? OriginalRecordVersion { get; set; }
    public byte[]? OriginalSessionVersion { get; set; }
    public string OriginalValuesJson { get; set; } = "{}";
    public Guid? AppliedSessionId { get; set; }
    public int Revision { get; set; }
    public DateTime? DecisionAtUtc { get; set; }
    public Guid? DecisionByUserId { get; set; }
    public string? Remarks { get; set; }
    public byte[]? FinalActionVersion { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public byte[] Version { get; set; } = [];
    public CorrectionItem Item() => new(Id, EmployeeId, WorkingDate.ToString("yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture), SessionId, Type,
        Utc(RequestedInUtc), RequestedOutUtc is { } end ? Utc(end) : null, Reason, Status, AssignedApproverUserId, IsDelegated,
        Convert.ToBase64String(Version), Revision, Utc(CreatedAtUtc), DecisionAtUtc is { } decided ? Utc(decided) : null, DecisionByUserId, Remarks, AppliedSessionId,
        EmployeeCode, EmployeeName);
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
