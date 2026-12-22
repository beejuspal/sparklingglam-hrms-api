namespace HRMS.Api.Features.People;

public sealed record LookupInput(string Code, string Name, bool IsActive, Guid? ParentDepartmentId = null, string? Address = null, string? Version = null);
public sealed record LookupItem(Guid Id, string Code, string Name, bool IsActive, Guid? ParentDepartmentId, string? Address, string Version);
public sealed record EmergencyContact(string Name, string Relationship, string Phone);
public sealed record PaymentDetails(string? PanNumber, string? SsfNumber, string? BankName, string? BankAccountName, string? BankAccountNumber);
public sealed record EmployeeInput(string EmployeeCode, string FirstName, string LastName, string WorkEmail, string? Phone, string JoiningDate, string? LeavingDate, string Status, string? Version = null, EmergencyContact? EmergencyContact = null, PaymentDetails? Payment = null);
public sealed record EmployeeItem(Guid Id, Guid? UserId, string EmployeeCode, string FirstName, string LastName, string WorkEmail, string? Phone, string JoiningDate, string? LeavingDate, string Status, string Version, EmergencyContact? EmergencyContact = null, Guid? PhotoFileObjectId = null, bool SignInDeactivated = false, PaymentDetails? Payment = null);
public sealed record EmployeePage(EmployeeItem[] Items, int Total, int Page, int PageSize);
public sealed record EmploymentInput(Guid DepartmentId, Guid DesignationId, Guid WorkLocationId, string EmploymentType, string EffectiveFrom, string? EffectiveTo, string Version);
public sealed record ManagerInput(Guid ManagerEmployeeId, string EffectiveFrom, string? EffectiveTo, string Version);
public sealed record EndAssignmentInput(string EffectiveTo, string Version);
public sealed record EmploymentItem(Guid Id, Guid DepartmentId, Guid DesignationId, Guid WorkLocationId, string EmploymentType, string EffectiveFrom, string? EffectiveTo);
public sealed record ManagerItem(Guid Id, Guid ManagerEmployeeId, string EffectiveFrom, string? EffectiveTo);
public sealed record AssignmentsResponse(EmploymentItem[] Employment, ManagerItem[] Managers);

internal sealed class EmployeeRow
{
    public Guid Id { get; set; }
    public Guid? UserId { get; set; }
    public string EmployeeCode { get; set; } = "";
    public string FirstName { get; set; } = "";
    public string LastName { get; set; } = "";
    public string WorkEmail { get; set; } = "";
    public string? Phone { get; set; }
    public DateTime JoiningDate { get; set; }
    public DateTime? LeavingDate { get; set; }
    public string Status { get; set; } = "";
    public byte[] Version { get; set; } = [];
    public string? EmergencyContactJson { get; set; }
    public Guid? PhotoFileObjectId { get; set; }
    public string? PanNumber { get; set; }
    public string? SsfNumber { get; set; }
    public string? BankName { get; set; }
    public string? BankAccountName { get; set; }
    public string? BankAccountNumber { get; set; }
    public EmployeeItem ToItem(bool includePhone = true) => new(Id, UserId, EmployeeCode, FirstName, LastName, WorkEmail, includePhone ? Phone : null,
        JoiningDate.ToString("yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture), LeavingDate?.ToString("yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture), Status, Convert.ToBase64String(Version), includePhone && EmergencyContactJson is not null ? global::System.Text.Json.JsonSerializer.Deserialize<EmergencyContact>(EmergencyContactJson) : null, includePhone ? PhotoFileObjectId : null, false, includePhone ? new PaymentDetails(PanNumber, SsfNumber, BankName, BankAccountName, BankAccountNumber) : null);
}
internal sealed class LookupRow
{
    public Guid Id { get; set; }
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
    public Guid? ParentDepartmentId { get; set; }
    public string? Address { get; set; }
    public byte[] Version { get; set; } = [];
    public LookupItem ToItem() => new(Id, Code, Name, IsActive, ParentDepartmentId, Address, Convert.ToBase64String(Version));
}
public sealed class PeopleFailure(string code, int status, string title) : Exception(title)
{
    public string Code { get; } = code;
    public int Status { get; } = status;
    public static PeopleFailure Invalid() => new("invalid_people_request", 400, "Check the supplied fields and dates.");
    public static PeopleFailure Missing() => new("not_found", 404, "This record is unavailable.");
    public static PeopleFailure Conflict(string title = "This change conflicts with an existing record or assignment.") => new("people_conflict", 409, title);
    public static PeopleFailure Stale() => new("concurrency_conflict", 409, "This record changed. Reload it before saving again.");
}
