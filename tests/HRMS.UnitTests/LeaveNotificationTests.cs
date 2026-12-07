using HRMS.Infrastructure.LeaveNotifications;

namespace HRMS.UnitTests;

public sealed class LeaveNotificationTests
{
    [Theory]
    [InlineData("https://hrms.example.test", false, false, true)]
    [InlineData("https://localhost:5173", false, true, true)]
    [InlineData("http://localhost:5173", true, true, true)]
    [InlineData("http://127.0.0.1:5173", true, true, true)]
    [InlineData("http://localhost:5173", false, true, false)]
    [InlineData("http://localhost:5173", true, false, false)]
    [InlineData("http://hrms.example.test", true, true, false)]
    [InlineData("https://user:password@hrms.example.test", false, false, false)]
    [InlineData("https://hrms.example.test?token=private", false, false, false)]
    [InlineData("https://hrms.example.test#private", false, false, false)]
    [InlineData("file:///C:/private", false, true, false)]
    [InlineData("/relative", false, true, false)]
    public void PublicLinksRequireHttpsOrExplicitDevelopmentLoopback(string url, bool allowLocalHttp, bool development, bool valid)
    {
        Assert.Equal(valid, new LeaveNotificationOptions { PublicAppUrl = url, AllowLocalHttp = allowLocalHttp }.IsValid(development));
    }

    [Fact]
    public void EmailLinksToAuthorizedRequestPageWithoutIncludingPrivateLeaveInformation()
    {
        var request = Guid.NewGuid();
        var body = LeaveEmailTemplate.Body("https://hrms.example.test/", request);
        Assert.Contains("https://hrms.example.test/app/leave/requests/" + request.ToString("D"), body);
        Assert.Contains("Sign in", body);
        Assert.DoesNotContain("?", body);
        Assert.DoesNotContain("OTP", body);
        Assert.DoesNotContain("approve?", body);
    }

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(7, 1920)]
    [InlineData(8, 3600)]
    [InlineData(100, 3600)]
    public void ProviderRetryBackoffIsBounded(int attempt, int expected)
    {
        Assert.Equal(expected, LeaveEmailDispatcher.RetryDelaySeconds(attempt));
    }
}
