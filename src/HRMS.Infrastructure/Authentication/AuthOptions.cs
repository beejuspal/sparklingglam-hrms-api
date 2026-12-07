namespace HRMS.Infrastructure.Authentication;

public sealed class AuthOptions
{
    public const string SectionName = "Authentication";
    public Guid OrganizationId { get; set; }
    public string Issuer { get; set; } = "SparklingGlam.HRMS";
    public string Audience { get; set; } = "SparklingGlam.Web";
    public string JwtSigningKey { get; set; } = "";
    public string CurrentOtpKeyId { get; set; } = "v1";
    public Dictionary<string, string> OtpHmacKeys { get; set; } = [];
    public string AbuseHmacKey { get; set; } = "";
    public string CurrentEmailKeyId { get; set; } = "v1";
    public Dictionary<string, string> EmailEncryptionKeys { get; set; } = [];
    public string DataProtectionKeyPath { get; set; } = "";
    public int OtpLifetimeSeconds { get; set; } = 300;
    public int ResendCooldownSeconds { get; set; } = 60;
    public int MaxOtpAttempts { get; set; } = 5;
    public int MaxOtpRequests { get; set; } = 3;
    public int RequestWindowSeconds { get; set; } = 900;
    public int MaxAccountVerifyAttempts { get; set; } = 10;
    public int MaxIpRequests { get; set; } = 20;
    public int MaxIpVerifyAttempts { get; set; } = 30;
    public int AccessTokenMinutes { get; set; } = 15;
    public int SessionAbsoluteDays { get; set; } = 7;
    public int SessionIdleHours { get; set; } = 24;
    public string[] AllowedOrigins { get; set; } = ["https://localhost:5173", "https://localhost:7080"];

    public bool IsValid()
    {
        static bool Key(string? value, bool exact = false)
        {
            try
            {
                var bytes = Convert.FromBase64String(value ?? "");
                return exact ? bytes.Length == 32 : bytes.Length >= 32;
            }
            catch (FormatException) { return false; }
        }
        return OrganizationId != Guid.Empty && !string.IsNullOrWhiteSpace(Issuer) &&
            !string.IsNullOrWhiteSpace(Audience) && Key(JwtSigningKey) && Key(AbuseHmacKey) &&
            OtpHmacKeys.TryGetValue(CurrentOtpKeyId, out var otp) && Key(otp) &&
            OtpHmacKeys.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && Key(pair.Value)) &&
            EmailEncryptionKeys.TryGetValue(CurrentEmailKeyId, out var email) && Key(email, true) &&
            EmailEncryptionKeys.All(pair => !string.IsNullOrWhiteSpace(pair.Key) && Key(pair.Value, true)) &&
            new[] { JwtSigningKey, AbuseHmacKey, otp, email }.Distinct(StringComparer.Ordinal).Count() == 4 &&
            OtpLifetimeSeconds is >= 60 and <= 600 && ResendCooldownSeconds is >= 30 and <= 300 &&
            MaxOtpAttempts is >= 1 and <= 10 && MaxOtpRequests is >= 1 and <= 10 &&
            RequestWindowSeconds is >= 300 and <= 3600 && MaxAccountVerifyAttempts is >= 1 and <= 30 &&
            MaxIpRequests is >= 1 and <= 1000 && MaxIpVerifyAttempts is >= 1 and <= 1000 &&
            AccessTokenMinutes is >= 1 and <= 15 && SessionAbsoluteDays is >= 1 and <= 30 &&
            SessionIdleHours is >= 1 and <= 168 && SessionIdleHours <= SessionAbsoluteDays * 24 &&
            AllowedOrigins.Length > 0 && AllowedOrigins.All(origin =>
                Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
                uri.UserInfo.Length == 0 && !uri.Host.Contains('*'));
    }
}
