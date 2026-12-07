using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace HRMS.Infrastructure.Authentication;

public sealed record AuthEmailPayload(Guid ChallengeId, string Recipient, string Code, DateTime ExpiresAtUtc);

public sealed class AuthCrypto(IOptions<AuthOptions> options)
{
    private readonly AuthOptions settings = options.Value;

    public string GenerateOtp() => RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    public static string NewSecret(int bytes = 32) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static byte[] HashBrowserContext(string context) => SHA256.HashData(Encoding.UTF8.GetBytes(context));
    public static byte[] HashRefreshToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public byte[] HashIdentity(string normalizedEmail) => HMACSHA256.HashData(
        Convert.FromBase64String(settings.AbuseHmacKey), Encode(settings.OrganizationId.ToString("N"), normalizedEmail));

    public byte[] HashOtp(Guid organization, Guid user, Guid challenge, string purpose, string otp, string? keyId = null) =>
        HMACSHA256.HashData(Convert.FromBase64String(settings.OtpHmacKeys[keyId ?? settings.CurrentOtpKeyId]),
            Encode(organization.ToString("N"), user.ToString("N"), challenge.ToString("N"), purpose, otp));

    public bool VerifyOtp(Guid organization, Guid user, Guid challenge, string purpose, string otp, byte[] expected, string keyId)
    {
        var known = settings.OtpHmacKeys.ContainsKey(keyId);
        var actual = HashOtp(organization, user, challenge, purpose, otp, known ? keyId : settings.CurrentOtpKeyId);
        return CryptographicOperations.FixedTimeEquals(actual, expected) && known;
    }

    public byte[] EncryptEmail(AuthEmailPayload payload, string? keyId = null)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        var result = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        try
        {
            using var aes = new AesGcm(Convert.FromBase64String(settings.EmailEncryptionKeys[keyId ?? settings.CurrentEmailKeyId]), 16);
            aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(28), result.AsSpan(12, 16),
                Encoding.UTF8.GetBytes("SparklingGlam.HRMS.AuthEmail.v1"));
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public AuthEmailPayload DecryptEmail(byte[] ciphertext, string keyId)
    {
        if (ciphertext.Length < 29) throw new CryptographicException("Invalid authentication delivery payload.");
        var plain = new byte[ciphertext.Length - 28];
        try
        {
            using var aes = new AesGcm(Convert.FromBase64String(settings.EmailEncryptionKeys[keyId]), 16);
            aes.Decrypt(ciphertext.AsSpan(0, 12), ciphertext.AsSpan(28), ciphertext.AsSpan(12, 16), plain,
                Encoding.UTF8.GetBytes("SparklingGlam.HRMS.AuthEmail.v1"));
            return JsonSerializer.Deserialize<AuthEmailPayload>(plain) ?? throw new CryptographicException("Invalid authentication delivery payload.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] Encode(params string[] values)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, true);
        foreach (var value in values) writer.Write(value);
        writer.Flush();
        return stream.ToArray();
    }
}
