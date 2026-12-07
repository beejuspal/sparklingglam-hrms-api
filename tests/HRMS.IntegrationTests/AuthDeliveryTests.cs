using System.Data;
using Dapper;
using HRMS.Infrastructure.AuthDelivery;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

public sealed class AuthDeliveryTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ConcurrentDispatchClaimsSendOnceAndScrubCiphertext()
    {
        var fixture = await Fixture.CreateAsync();
        var sender = new Sender();
        var result = await Task.WhenAll(fixture.Dispatcher(sender).DispatchOneAsync(default), fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Single(result, value => value);
        Assert.Equal(1, sender.Count);
        await fixture.AssertStateAsync("Sent", false);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ProviderFailureRetriesThenScrubsTerminalPayload()
    {
        var fixture = await Fixture.CreateAsync();
        var sender = new Sender { Fail = true };
        var dispatcher = fixture.Dispatcher(sender);
        await dispatcher.DispatchOneAsync(default);
        await fixture.AssertStateAsync("Pending", true);
        fixture.Clock.Advance(20);
        await dispatcher.DispatchOneAsync(default);
        fixture.Clock.Advance(20);
        await dispatcher.DispatchOneAsync(default);
        await fixture.AssertStateAsync("Failed", false);
        Assert.Equal(3, sender.Count);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ExpiredPayloadIsScrubbedWithoutSending()
    {
        var fixture = await Fixture.CreateAsync();
        fixture.Clock.Advance(301);
        var sender = new Sender();
        Assert.False(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        await fixture.AssertStateAsync("Expired", false);
        Assert.Equal(0, sender.Count);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SupersededChallengeAndInactiveOrganizationCannotDeliver()
    {
        var superseded = await Fixture.CreateAsync();
        await superseded.ExecuteAsync("UPDATE auth.LoginOtps SET Status='Invalidated',InvalidatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Organization; ");
        var sender = new Sender();
        Assert.False(await superseded.Dispatcher(sender).DispatchOneAsync(default));
        await superseded.AssertStateAsync("Cancelled", false);
        var inactive = await Fixture.CreateAsync();
        await inactive.ExecuteAsync("UPDATE org.Organizations SET Status='Inactive' WHERE Id=@Organization;");
        Assert.True(await inactive.Dispatcher(sender).DispatchOneAsync(default));
        await inactive.AssertStateAsync("Cancelled", false);
        Assert.Equal(0, sender.Count);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AbandonedLeaseIsRecoveredWithoutPersistingPlaintext()
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.ExecuteAsync("""
            UPDATE auth.AuthEmailDispatches SET Status='Leased',LeaseOwner='crashed-worker',
            LeaseUntilUtc=DATEADD(second,1,@Now),AttemptCount=1 WHERE OrganizationId=@Organization;
            """);
        fixture.Clock.Advance(2);
        var sender = new Sender();
        Assert.True(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        await fixture.AssertStateAsync("Sent", false);
        Assert.Equal(1, sender.Count);
    }

    private sealed class Sender : IAuthEmailSender
    {
        private int count;
        public int Count => count;
        public bool Fail { get; init; }
        public async Task SendAsync(AuthEmailPayload payload, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            Assert.Matches("^[0-9]{6}$", payload.Code);
            await Task.Delay(50, cancellationToken);
            if (Fail) throw new IOException("Synthetic provider failure; not an SMTP request.");
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private sealed class Fixture
    {
        public required IConfiguration Configuration { get; init; }
        public required AuthOptions Settings { get; init; }
        public required string ConnectionString { get; init; }
        public Clock Clock { get; } = new();
        public AuthCrypto Crypto => new(Options.Create(Settings));
        public AuthEmailDispatcher Dispatcher(IAuthEmailSender sender) =>
            new(new SqlConnectionFactory(Configuration), Crypto, Options.Create(Settings), sender, Clock);

        public static async Task<Fixture> CreateAsync()
        {
            var connectionString = Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING")!;
            Assert.Equal("SparklingGlamHrms_Tests", new SqlConnectionStringBuilder(connectionString).InitialCatalog);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(AuthTestSettings.Create())
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Hrms"] = connectionString }).Build();
            var settings = configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>()!;
            var fixture = new Fixture { Configuration = configuration, Settings = settings, ConnectionString = connectionString };
            var user = Guid.NewGuid();
            var challenge = Guid.NewGuid();
            var recipient = $"delivery-{user:N}@example.test";
            var code = fixture.Crypto.GenerateOtp();
            var now = fixture.Clock.GetUtcNow().UtcDateTime;
            var expires = now.AddMinutes(5);
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            var parameters = new DynamicParameters(new
            {
                Organization = settings.OrganizationId,
                Code = $"d{settings.OrganizationId:N}",
                User = user,
                Recipient = recipient,
                Normalized = recipient.ToUpperInvariant(),
                Challenge = challenge,
                Identity = fixture.Crypto.HashIdentity(recipient.ToUpperInvariant()),
                Context = AuthCrypto.HashBrowserContext(AuthCrypto.NewSecret()),
                Digest = fixture.Crypto.HashOtp(settings.OrganizationId, user, challenge, "Login", code),
                Encrypted = fixture.Crypto.EncryptEmail(new(challenge, recipient, code, expires))
            });
            parameters.Add("Now", now, DbType.DateTime2);
            parameters.Add("Expires", expires, DbType.DateTime2);
            await connection.ExecuteAsync("""
                INSERT org.Organizations(Id,Code,Name,TimeZoneId,Currency,Status)
                VALUES(@Organization,@Code,'Isolated delivery test','Asia/Kathmandu','NPR','Active');
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
                VALUES(@User,@Organization,@Recipient,@Normalized,'Test','Employee','Active',1);
                INSERT auth.LoginOtps(Id,OrganizationId,UserId,IdentityKey,BrowserContextHash,CodeHmac,HmacKeyVersion,Status,ExpiresAtUtc,MaxAttempts,CreatedAtUtc)
                VALUES(@Challenge,@Organization,@User,@Identity,@Context,@Digest,'v1','Active',@Expires,5,@Now);
                INSERT auth.AuthEmailDispatches(Id,OrganizationId,LoginOtpId,EncryptedPayload,EncryptionKeyVersion,ExpiresAtUtc,NextAttemptAtUtc)
                VALUES(NEWID(),@Organization,@Challenge,@Encrypted,'v1',@Expires,@Now);
                """, parameters);
            return fixture;
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.ExecuteAsync(sql, new { Organization = Settings.OrganizationId, Now = Clock.GetUtcNow().UtcDateTime });
        }

        public async Task AssertStateAsync(string status, bool ciphertextPresent)
        {
            await using var connection = new SqlConnection(ConnectionString);
            var state = await connection.QuerySingleAsync<State>("""
                SELECT Status,CAST(CASE WHEN EncryptedPayload IS NULL THEN 0 ELSE 1 END AS bit) AS HasCiphertext
                FROM auth.AuthEmailDispatches WHERE OrganizationId=@Organization;
                """, new { Organization = Settings.OrganizationId });
            Assert.Equal(status, state.Status);
            Assert.Equal(ciphertextPresent, state.HasCiphertext);
        }
        private sealed record State(string Status, bool HasCiphertext);
    }
}
