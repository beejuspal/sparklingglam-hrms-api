using HRMS.Infrastructure.AuthDelivery;

namespace HRMS.UnitTests;

public sealed class SmtpConfigurationTests
{
    [Fact]
    public void RealSmtpRequiresCredentialsAndLocalCaptureCannotEscapeDevelopment()
    {
        var settings = new SmtpOptions { Host = "smtp.gmail.com", Port = 587, From = "sender@example.test" };
        Assert.False(settings.IsValid(true));
        settings.Username = "sender@example.test";
        settings.Password = "synthetic-test-value";
        Assert.True(settings.IsValid(false));
        settings.AllowLocalUnencrypted = true;
        Assert.False(settings.IsValid(true));
        settings.Host = "127.0.0.1";
        Assert.False(settings.IsValid(false));
        Assert.True(settings.IsValid(true));
    }
}
