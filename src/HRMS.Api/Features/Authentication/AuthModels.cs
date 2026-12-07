namespace HRMS.Api.Features.Authentication;

public sealed record SessionInfo(Guid Id, DateTime AuthenticatedAtUtc, DateTime AbsoluteExpiresAtUtc, string AuthMethod);
public sealed record MeResponse(Guid Id, Guid? EmployeeId, string DisplayName, string Email, string[] Roles, string[] Permissions, SessionInfo Session);
public sealed record OtpResponse(Guid ChallengeId, int ExpiresInSeconds, int ResendAfterSeconds, string Message);
public sealed record VerifyResponse(MeResponse User, string[] Permissions);
public sealed record SessionItem(Guid Id, bool IsCurrent, DateTime CreatedAtUtc, DateTime LastActivityAtUtc, DateTime AbsoluteExpiresAtUtc, string? DeviceLabel);
public enum AuthFailure { None, Invalid, Throttled, NotFound }
public sealed record OtpOutcome(AuthFailure Failure, OtpResponse? Response = null);
public sealed record LoginOutcome(AuthFailure Failure, MeResponse? User = null, string? AccessToken = null, string? RefreshToken = null);

internal sealed class UserRow
{
    public Guid Id { get; set; }
    public Guid OrganizationId { get; set; }
    public Guid? EmployeeId { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Status { get; set; } = "";
    public string OrganizationStatus { get; set; } = "";
    public bool IsEmploymentEligible { get; set; }
    public string TimeZoneId { get; set; } = "";
    public string? EmploymentStatus { get; set; }
    public DateTime? JoiningDate { get; set; }
    public DateTime? LeavingDate { get; set; }
    public long SecurityVersion { get; set; }
    public bool Eligible => Status == "Active" && OrganizationStatus == "Active" && IsEmploymentEligible;
}

internal sealed class OtpRow
{
    public Guid Id { get; set; }
    public Guid? UserId { get; set; }
    public byte[] IdentityKey { get; set; } = [];
    public byte[] BrowserContextHash { get; set; } = [];
    public byte[] CodeHmac { get; set; } = [];
    public string HmacKeyVersion { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; }
    public int AttemptCount { get; set; }
    public int MaxAttempts { get; set; }
}

internal sealed class SessionRow
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public long SecurityVersion { get; set; }
    public DateTime AuthenticatedAtUtc { get; set; }
    public DateTime LastActivityAtUtc { get; set; }
    public DateTime IdleExpiresAtUtc { get; set; }
    public DateTime AbsoluteExpiresAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? RevokedAtUtc { get; set; }
    public string AuthMethod { get; set; } = "";
    public string? DeviceLabel { get; set; }
}

internal sealed class RefreshRow
{
    public Guid Id { get; set; }
    public Guid UserSessionId { get; set; }
    public Guid UserId { get; set; }
    public string Status { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; }
}
