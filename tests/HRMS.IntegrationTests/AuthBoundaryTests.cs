using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.System.GetStatus;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace HRMS.IntegrationTests;

public sealed class AuthBoundaryTests
{
    private static WebApplicationFactory<StatusResponse> Factory() => new WebApplicationFactory<StatusResponse>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(AuthTestSettings.Create()));
    });

    [Theory]
    [InlineData("employee+payroll@example.invalid", "EMPLOYEE+PAYROLL@EXAMPLE.INVALID")]
    [InlineData("  Employee.Name@example.invalid  ", "EMPLOYEE.NAME@EXAMPLE.INVALID")]
    [InlineData("Display Name <employee@example.invalid>", null)]
    [InlineData("not-an-email", null)]
    [InlineData("employee@example.invalid\r\nX-Test: bad", null)]
    public void EmailNormalizationNeverStripsAliasesOrAcceptsHeaderSyntax(string input, string? expected) => Assert.Equal(expected, AuthService.NormalizeEmail(input));

    [Fact]
    public async Task AnonymousCsrfCookieIsSecureAndPlainHttpAuthIsRejected()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient(new() { BaseAddress = new("https://localhost"), HandleCookies = false });
        using var response = await client.GetAsync("/api/v1/auth/csrf");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var cookie in response.Headers.GetValues("Set-Cookie"))
            Assert.True(cookie.Contains("secure", StringComparison.OrdinalIgnoreCase) && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && cookie.Contains("path=/", StringComparison.OrdinalIgnoreCase), "An authentication context cookie is missing required attributes.");
        using var plain = await client.GetAsync("http://localhost/api/v1/auth/csrf");
        Assert.Equal(HttpStatusCode.BadRequest, plain.StatusCode);
    }

    [Theory]
    [InlineData("/request-otp")]
    [InlineData("/resend-otp")]
    [InlineData("/verify-otp")]
    [InlineData("/refresh")]
    [InlineData("/logout")]
    public async Task UnsafeAnonymousAuthRejectsMissingCsrfWithoutSql(string route)
    {
        await using var factory = Factory();
        using var client = factory.CreateClient(new() { BaseAddress = new("https://localhost") });
        client.DefaultRequestHeaders.Add("Origin", "https://localhost");
        using var response = await client.PostAsJsonAsync($"/api/v1/auth{route}", new { email = "employee@example.invalid", challengeId = Guid.NewGuid(), otp = "000007" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AnonymousSessionReadsAndUnknownOriginAreRejected()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient(new() { BaseAddress = new("https://localhost") });
        using var me = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        client.DefaultRequestHeaders.Add("Origin", "https://untrusted.example.invalid");
        using var denied = await client.PostAsJsonAsync("/api/v1/auth/request-otp", new { email = "employee@example.invalid" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task IpLimiterRejectsRequestsBeforeUnconfiguredSqlIsReached()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient(new() { BaseAddress = new("https://localhost") });
        client.DefaultRequestHeaders.Add("Origin", "https://localhost");
        for (var index = 0; index < 20; index++)
        {
            using var response = await client.PostAsJsonAsync("/api/v1/auth/request-otp", new { email = "employee@example.invalid" });
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode); // Missing CSRF: no SQL call.
        }
        using var limited = await client.PostAsJsonAsync("/api/v1/auth/request-otp", new { email = "employee@example.invalid" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("60", Assert.Single(limited.Headers.GetValues("Retry-After")));
    }

    [Fact]
    public async Task CredentialedCorsAllowsOnlyTheConfiguredOrigin()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient(new() { BaseAddress = new("https://localhost") });
        foreach (var origin in new[] { "https://localhost:5173", "https://untrusted.example.invalid" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, "/api/v1/auth/request-otp");
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "POST");
            request.Headers.Add("Access-Control-Request-Headers", "content-type,x-csrf-token");
            using var response = await client.SendAsync(request);
            if (origin == "https://localhost:5173")
            {
                Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
                Assert.Equal("true", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Credentials")));
            }
            else Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        }
    }
}
