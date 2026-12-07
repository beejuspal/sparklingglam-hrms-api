using System.Net;
using System.Net.Http.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.System.GetStatus;
using HRMS.Infrastructure.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.IntegrationTests;

public sealed class PasswordlessSqlTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task LoginIssuesCookieOnlyTokensAndCurrentPermissions()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var (challenge, code) = await fixture.IssueAsync();
        using var response = await fixture.Browser.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.False(text.Contains("accessToken", StringComparison.OrdinalIgnoreCase), "A token appeared in JSON.");
        foreach (var value in response.Headers.GetValues("Set-Cookie"))
            Assert.True(value.Contains("secure", StringComparison.OrdinalIgnoreCase) && value.Contains("httponly", StringComparison.OrdinalIgnoreCase) && value.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase), "An auth cookie is missing required attributes.");
        using var meResponse = await fixture.Browser.GetAsync("/me");
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        var me = await meResponse.Content.ReadFromJsonAsync<MeResponse>();
        Assert.Equal(fixture.UserId, me!.Id);
        Assert.Contains("Employee", me.Roles);
        Assert.Contains("attendance.read.own", me.Permissions);
        Assert.DoesNotContain("salary.manage", me.Permissions);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.RefreshTokens WHERE OrganizationId=@Org AND DATALENGTH(TokenHash)=32;"));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND EncryptedPayload IS NOT NULL;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ConcurrentVerificationConsumesChallengeExactlyOnceAndRejectsReplay()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var (challenge, code) = await fixture.IssueAsync();
        using var other = fixture.Browser.Clone();
        var requests = await Task.WhenAll(fixture.Browser.PostAsync("/verify-otp", new { challengeId = challenge, otp = code }), other.PostAsync("/verify-otp", new { challengeId = challenge, otp = code }));
        try
        {
            Assert.Equal(1, requests.Count(response => response.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, requests.Count(response => response.StatusCode == HttpStatusCode.BadRequest));
            Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org;"));
            // A new anonymous browser with the original context still cannot reuse the consumed challenge.
            using var replay = other.Clone();
            using var result = await replay.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
            Assert.NotEqual(HttpStatusCode.OK, result.StatusCode);
        }
        finally { foreach (var response in requests) response.Dispose(); }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task FiveIncorrectAttemptsAreDurableAndCorrectCodeCannotReviveChallenge()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var (challenge, code) = await fixture.IssueAsync();
        var wrong = code == "000000" ? "000001" : "000000";
        for (var index = 0; index < 5; index++)
        {
            using var response = await fixture.Browser.PostAsync("/verify-otp", new { challengeId = challenge, otp = wrong });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(5, await fixture.ScalarAsync<int>("SELECT AttemptCount FROM auth.LoginOtps WHERE OrganizationId=@Org AND Id=@Id;", new { Id = challenge }));
        Assert.Equal("Exhausted", await fixture.ScalarAsync<string>("SELECT Status FROM auth.LoginOtps WHERE OrganizationId=@Org AND Id=@Id;", new { Id = challenge }));
        using var correct = await fixture.Browser.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
        Assert.Equal(HttpStatusCode.BadRequest, correct.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ExpiredOrBrowserSwappedChallengeCannotAuthenticate()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var (challenge, code) = await fixture.IssueAsync();
        using var stranger = fixture.NewBrowser();
        await stranger.CsrfAsync();
        using var swapped = await stranger.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
        Assert.Equal(HttpStatusCode.BadRequest, swapped.StatusCode);
        await fixture.ExecuteAsync("UPDATE auth.LoginOtps SET CreatedAtUtc=DATEADD(MINUTE,-10,SYSUTCDATETIME()),ExpiresAtUtc=DATEADD(MINUTE,-5,SYSUTCDATETIME()) WHERE OrganizationId=@Org AND Id=@Id;", new { Id = challenge });
        using var expired = await fixture.Browser.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
        Assert.Equal(HttpStatusCode.BadRequest, expired.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ResendCooldownAccountBudgetAndInvalidationAreEnforcedBySql()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var (first, oldCode) = await fixture.IssueAsync();
        using var cooldown = await fixture.Browser.PostAsync("/resend-otp", new { challengeId = first });
        Assert.Equal(HttpStatusCode.TooManyRequests, cooldown.StatusCode);
        await fixture.BackdateRequestsAsync();
        using var resent = await fixture.Browser.PostAsync("/resend-otp", new { challengeId = first });
        Assert.Equal(HttpStatusCode.Accepted, resent.StatusCode);
        var second = (await resent.Content.ReadFromJsonAsync<OtpResponse>())!.ChallengeId;
        using var old = await fixture.Browser.PostAsync("/verify-otp", new { challengeId = first, otp = oldCode });
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);
        await fixture.BackdateRequestsAsync();
        using var third = await fixture.Browser.PostAsync("/request-otp", new { email = fixture.Email });
        Assert.Equal(HttpStatusCode.Accepted, third.StatusCode);
        await fixture.BackdateRequestsAsync();
        using var limited = await fixture.Browser.PostAsync("/resend-otp", new { challengeId = (await third.Content.ReadFromJsonAsync<OtpResponse>())!.ChallengeId });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("Invalidated", await fixture.ScalarAsync<string>("SELECT Status FROM auth.LoginOtps WHERE OrganizationId=@Org AND Id=@Id;", new { Id = second }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task UnknownAndInactiveAccountsHaveSamePublicResponseAndCannotSignIn()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.Browser.CsrfAsync();
        using var unknown = await fixture.Browser.PostAsync("/request-otp", new { email = $"unknown-{Guid.NewGuid():N}@example.invalid" });
        await fixture.ExecuteAsync("UPDATE auth.Users SET Status='Inactive',IsEmploymentEligible=0 WHERE OrganizationId=@Org AND Id=@User;", new { User = fixture.UserId });
        using var inactive = await fixture.Browser.PostAsync("/request-otp", new { email = fixture.Email });
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        Assert.Equal(unknown.StatusCode, inactive.StatusCode);
        var first = (await unknown.Content.ReadFromJsonAsync<OtpResponse>())!;
        var second = (await inactive.Content.ReadFromJsonAsync<OtpResponse>())!;
        Assert.Equal(first.Message, second.Message); Assert.Equal(first.ExpiresInSeconds, second.ExpiresInSeconds); Assert.Equal(first.ResendAfterSeconds, second.ResendAfterSeconds);
        using var verify = await fixture.Browser.PostAsync("/verify-otp", new { challengeId = second.ChallengeId, otp = "000000" });
        Assert.Equal(HttpStatusCode.BadRequest, verify.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND Status IN ('Pending','Leased');"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RefreshRotatesAndReplayRevokesFamilyEvenExistingAccessToken()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        var previous = fixture.Browser.Cookie(AuthHttp.RefreshCookie);
        using var rotated = await fixture.Browser.PostAsync("/refresh", new { });
        Assert.Equal(HttpStatusCode.NoContent, rotated.StatusCode);
        Assert.True(previous != fixture.Browser.Cookie(AuthHttp.RefreshCookie), "Refresh rotation did not replace the token.");
        fixture.Browser.SetCookie(AuthHttp.RefreshCookie, previous);
        using var replay = await fixture.Browser.PostAsync("/refresh", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org AND RevokedAtUtc IS NOT NULL;"));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthenticationAuditLogs WHERE OrganizationId=@Org AND Outcome='ReuseDetected';"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ConcurrentRefreshHasOnlyOneReplacementAndCommitsReuseRevocation()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        using var other = fixture.Browser.Clone();
        var responses = await Task.WhenAll(fixture.Browser.PostAsync("/refresh", new { }), other.PostAsync("/refresh", new { }));
        try
        {
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.NoContent));
            Assert.Equal(1, responses.Count(response => response.StatusCode == HttpStatusCode.Unauthorized));
            Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.RefreshTokens WHERE OrganizationId=@Org;"));
            Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org AND RevokedAtUtc IS NOT NULL;"));
        }
        finally { foreach (var response in responses) response.Dispose(); }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task DeactivationAndRoleChangesTakeEffectOnNextRequestWithoutJwtExpiry()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        await fixture.ExecuteAsync("UPDATE auth.Roles SET Code='Manager' WHERE OrganizationId=@Org; UPDATE auth.Users SET SecurityVersion=SecurityVersion+1 WHERE OrganizationId=@Org AND Id=@User;", new { User = fixture.UserId });
        using var changed = await fixture.Browser.GetAsync("/me");
        Assert.Equal(HttpStatusCode.Unauthorized, changed.StatusCode);
        await fixture.BackdateRequestsAsync();
        await fixture.LoginAsync();
        await fixture.ExecuteAsync("UPDATE auth.Users SET IsEmploymentEligible=0,Status='Inactive' WHERE OrganizationId=@Org AND Id=@User;", new { User = fixture.UserId });
        using var deactivated = await fixture.Browser.GetAsync("/me");
        Assert.Equal(HttpStatusCode.Unauthorized, deactivated.StatusCode);
        using var refresh = await fixture.Browser.PostAsync("/refresh", new { });
        Assert.NotEqual(HttpStatusCode.NoContent, refresh.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SessionOwnershipCsrfAndLogoutAllAreEnforced()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        using var unknown = await fixture.Browser.DeleteAsync($"/sessions/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var noCsrf = fixture.Browser.Clone(); noCsrf.Csrf = null;
        using var rejected = await noCsrf.PostAsync("/logout-all", new { });
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var me = await fixture.Browser.GetAsync("/me"); Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        using var all = await fixture.Browser.PostAsync("/logout-all", new { }); Assert.Equal(HttpStatusCode.NoContent, all.StatusCode);
        using var ended = await fixture.Browser.GetAsync("/me"); Assert.Equal(HttpStatusCode.Unauthorized, ended.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org AND RevokedAtUtc IS NULL;"));
    }
}

internal sealed class AuthFixture : IAsyncDisposable
{
    private readonly string connectionString;
    public Guid OrganizationId { get; }
    public Guid UserId { get; }
    public string Email { get; }
    public WebApplicationFactory<StatusResponse> Factory { get; }
    public TestBrowser Browser { get; }

    private AuthFixture(string connection, Guid organization, Guid user, string email, WebApplicationFactory<StatusResponse> factory)
    { connectionString = connection; OrganizationId = organization; UserId = user; Email = email; Factory = factory; Browser = NewBrowser(); }

    public static async Task<AuthFixture> CreateAsync(Action<IServiceCollection>? configureServices = null)
    {
        var connection = Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING")!;
        if (new SqlConnectionStringBuilder(connection).InitialCatalog != "SparklingGlamHrms_Tests") throw new InvalidOperationException("Dedicated test database is required.");
        var organization = Guid.NewGuid(); var user = Guid.NewGuid(); var role = Guid.NewGuid();
        var email = $"employee-{user:N}@example.invalid";
        await using (var sql = new SqlConnection(connection))
        {
            await sql.OpenAsync();
            await sql.ExecuteAsync("""
                INSERT org.Organizations(Id,Code,Name,TimeZoneId,Currency,Status) VALUES(@Org,@Code,'Authentication integration test','Asia/Kathmandu','NPR','Active');
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
                VALUES(@User,@Org,@Email,@Normalized,'Test Employee','Employee','Active',1);
                INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(@Role,@Org,'Employee','Employee');
                INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@User,@Role);
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,@Role,Id FROM auth.Permissions WHERE Code IN ('attendance.read.own','employees.read.own','attendance.write.own','attendance.correction.create');
                """, new { Org = organization, Code = organization.ToString("N"), User = user, Email = email, Normalized = AuthService.NormalizeEmail(email), Role = role });
        }
        var settings = AuthTestSettings.Create(organization); settings["ConnectionStrings:Hrms"] = connection;
        var factory = new WebApplicationFactory<StatusResponse>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(settings));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                configureServices?.Invoke(services);
            });
        });
        return new(connection, organization, user, email, factory);
    }

    public TestBrowser NewBrowser() => new(Factory);
    public async Task<(Guid Challenge, string Code)> IssueAsync()
    {
        await Browser.CsrfAsync();
        using var response = await Browser.PostAsync("/request-otp", new { email = Email });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var challenge = (await response.Content.ReadFromJsonAsync<OtpResponse>())!.ChallengeId;
        await using var connection = new SqlConnection(connectionString);
        var delivery = await connection.QuerySingleAsync<DeliveryRow>("SELECT EncryptedPayload,EncryptionKeyVersion FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND LoginOtpId=@Id;", new { Org = OrganizationId, Id = challenge });
        var code = Factory.Services.GetRequiredService<AuthCrypto>().DecryptEmail(delivery.EncryptedPayload, delivery.EncryptionKeyVersion).Code;
        return (challenge, code);
    }
    public async Task LoginAsync()
    {
        var (id, code) = await IssueAsync();
        using var response = await Browser.PostAsync("/verify-otp", new { challengeId = id, otp = code });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await Browser.CsrfAsync();
    }
    public Task BackdateRequestsAsync() => ExecuteAsync("UPDATE auth.AuthRateLimitEvents SET OccurredAtUtc=DATEADD(SECOND,-61,SYSUTCDATETIME()) WHERE OrganizationId=@Org AND EventType='Request';");
    public async Task ExecuteAsync(string sql, object? extra = null)
    {
        await using var connection = new SqlConnection(connectionString); var parameters = new DynamicParameters(extra); parameters.Add("Org", OrganizationId);
        await connection.ExecuteAsync(sql, parameters);
    }
    public async Task<T> ScalarAsync<T>(string sql, object? extra = null)
    {
        await using var connection = new SqlConnection(connectionString); var parameters = new DynamicParameters(extra); parameters.Add("Org", OrganizationId);
        return (await connection.ExecuteScalarAsync<T>(sql, parameters))!;
    }
    public async ValueTask DisposeAsync() { Browser.Dispose(); await Factory.DisposeAsync(); }
    private sealed class DeliveryRow { public byte[] EncryptedPayload { get; set; } = []; public string EncryptionKeyVersion { get; set; } = ""; }
}

internal sealed class TestBrowser : IDisposable
{
    private readonly WebApplicationFactory<StatusResponse> factory;
    private readonly HttpClient client;
    private readonly Dictionary<string, string> cookies = [];
    public string? Csrf { get; set; }
    public TestBrowser(WebApplicationFactory<StatusResponse> factory)
    { this.factory = factory; client = factory.CreateClient(new() { BaseAddress = new("https://localhost"), HandleCookies = false }); }
    public TestBrowser Clone()
    {
        var result = new TestBrowser(factory) { Csrf = Csrf };
        foreach (var cookie in cookies) result.cookies[cookie.Key] = cookie.Value;
        return result;
    }
    public string Cookie(string name) => cookies[name];
    public void SetCookie(string name, string value) => cookies[name] = value;
    public async Task CsrfAsync()
    {
        using var response = await GetAsync("/csrf"); Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Csrf = (await response.Content.ReadFromJsonAsync<CsrfResponse>())!.RequestToken;
    }
    public Task<HttpResponseMessage> GetAsync(string path) => SendAsync(HttpMethod.Get, path);
    public Task<HttpResponseMessage> PostAsync(string path, object body, string? idempotencyKey = null) => SendAsync(HttpMethod.Post, path, body, idempotencyKey);
    public Task<HttpResponseMessage> DeleteAsync(string path) => SendAsync(HttpMethod.Delete, path);
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path.StartsWith("/api/", StringComparison.Ordinal) ? path : $"/api/v1/auth{path}");
        request.Headers.Add("Origin", "https://localhost");
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", cookies.Select(cookie => $"{cookie.Key}={cookie.Value}")));
        if (Csrf is not null) request.Headers.Add(AuthHttp.CsrfHeader, Csrf);
        if (body is not null) request.Content = JsonContent.Create(body);
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
            foreach (var value in values)
            {
                var pair = value.Split(';')[0].Split('=', 2);
                if (pair.Length != 2) continue;
                if (pair[1].Length == 0) cookies.Remove(pair[0]); else cookies[pair[0]] = pair[1];
            }
        return response;
    }
    public void Dispose() => client.Dispose();
    private sealed record CsrfResponse(string RequestToken);
}
