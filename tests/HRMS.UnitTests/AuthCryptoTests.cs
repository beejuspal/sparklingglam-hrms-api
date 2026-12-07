using System.Security.Cryptography;
using HRMS.Infrastructure.Authentication;
using Microsoft.Extensions.Options;

namespace HRMS.UnitTests;

public sealed class AuthCryptoTests
{
    private static AuthOptions Settings()
    {
        static string Key() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        return new()
        {
            OrganizationId = Guid.NewGuid(),
            JwtSigningKey = Key(),
            AbuseHmacKey = Key(),
            OtpHmacKeys = new() { ["v1"] = Key(), ["old"] = Key() },
            EmailEncryptionKeys = new() { ["v1"] = Key(), ["old"] = Key() }
        };
    }

    [Fact]
    public void OtpDigestBindsUserChallengeOrganizationPurposeAndKeyVersion()
    {
        var settings = Settings();
        var crypto = new AuthCrypto(Options.Create(settings));
        var user = Guid.NewGuid(); var challenge = Guid.NewGuid();
        var digest = crypto.HashOtp(settings.OrganizationId, user, challenge, "Login", "000007", "old");
        Assert.True(crypto.VerifyOtp(settings.OrganizationId, user, challenge, "Login", "000007", digest, "old"));
        Assert.False(crypto.VerifyOtp(settings.OrganizationId, user, challenge, "Login", "000007", digest, "v1"));
        Assert.False(crypto.VerifyOtp(Guid.NewGuid(), user, challenge, "Login", "000007", digest, "old"));
        Assert.False(crypto.VerifyOtp(settings.OrganizationId, Guid.NewGuid(), challenge, "Login", "000007", digest, "old"));
        Assert.False(crypto.VerifyOtp(settings.OrganizationId, user, Guid.NewGuid(), "Login", "000007", digest, "old"));
        Assert.False(crypto.VerifyOtp(settings.OrganizationId, user, challenge, "Other", "000007", digest, "old"));
        Assert.False(crypto.VerifyOtp(settings.OrganizationId, user, challenge, "Login", "000007", digest, "unknown"));
    }

    [Fact]
    public void EmailPayloadIsAuthenticatedEncryptedAndOldKeysCanDecrypt()
    {
        var crypto = new AuthCrypto(Options.Create(Settings()));
        var value = new AuthEmailPayload(Guid.NewGuid(), "employee@example.invalid", "000007", DateTime.UtcNow.AddMinutes(5));
        var encrypted = crypto.EncryptEmail(value, "old");
        Assert.Equal(value, crypto.DecryptEmail(encrypted, "old"));
        encrypted[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => crypto.DecryptEmail(encrypted, "old"));
    }

    [Fact]
    public void SecretsAndOtpHaveRequiredFormatAndHashOnlyStorageMaterial()
    {
        var crypto = new AuthCrypto(Options.Create(Settings()));
        for (var index = 0; index < 100; index++) Assert.Matches("^[0-9]{6}$", crypto.GenerateOtp());
        var secret = AuthCrypto.NewSecret();
        Assert.True(secret.Length >= 43, "Refresh secret entropy/encoding is insufficient.");
        Assert.Equal(32, AuthCrypto.HashRefreshToken(secret).Length);
        Assert.NotEqual(AuthCrypto.HashRefreshToken(secret), AuthCrypto.HashRefreshToken(AuthCrypto.NewSecret()));
    }

    [Fact]
    public void ConfigurationRejectsMissingRepeatedOrShortKeysAndUnsafeOrigins()
    {
        var settings = Settings();
        Assert.True(settings.IsValid());
        settings.JwtSigningKey = settings.AbuseHmacKey;
        Assert.False(settings.IsValid());
        settings = Settings(); settings.AllowedOrigins = ["http://localhost"];
        Assert.False(settings.IsValid());
        settings = Settings(); settings.OtpHmacKeys["v1"] = Convert.ToBase64String(new byte[4]);
        Assert.False(settings.IsValid());
    }
}
