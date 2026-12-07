namespace HRMS.Api.Features.Users;

/// <summary>A sign-in account. Employee accounts are created with the employee record (People); this feature creates administrator accounts and manages roles.</summary>
public sealed record UserItem(Guid Id, string Email, string DisplayName, string AccountKind, string Status, bool IsActive, Guid? EmployeeId, string? EmployeeCode,
    string[] Roles, DateTime? LastSignInAtUtc, string Version);
public sealed record UserCreateInput(string Email, string DisplayName, string[] Roles, string IdempotencyKey);
public sealed record UserRolesInput(string[] Roles, string Version);
public sealed record UserStatusInput(bool Active, string Version);
