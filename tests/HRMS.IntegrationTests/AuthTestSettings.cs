using System.Security.Cryptography;

namespace HRMS.IntegrationTests;

internal static class AuthTestSettings
{
    public static Dictionary<string, string?> Create(Guid? organization = null)
    {
        static string Key() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return new()
        {
            ["Authentication:OrganizationId"] = (organization ?? Guid.NewGuid()).ToString(),
            ["Authentication:JwtSigningKey"] = Key(),
            ["Authentication:AbuseHmacKey"] = Key(),
            ["Authentication:OtpHmacKeys:v1"] = Key(),
            ["Authentication:CurrentOtpKeyId"] = "v1",
            ["Authentication:EmailEncryptionKeys:v1"] = Key(),
            ["Authentication:CurrentEmailKeyId"] = "v1",
            ["Authentication:AllowedOrigins:0"] = "https://localhost",
            ["Authentication:AllowedOrigins:1"] = "https://localhost:5173",
            ["Authentication:DataProtectionKeyPath"] = "",
            ["ConnectionStrings:Hrms"] = ""
        };
    }
}
