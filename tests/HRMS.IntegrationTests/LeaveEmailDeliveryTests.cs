using Dapper;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.LeaveNotifications;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

/// <summary>Dedicated-test-database cases. These never fall back to Development or send SMTP.</summary>
public sealed class LeaveEmailDeliveryTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task DomainEventDeduplicatesAndConcurrentClaimsSendOnce()
    {
        var fixture = await Fixture.CreateAsync();
        await fixture.QueueAsync(); await fixture.QueueAsync();
        Assert.Equal(1, await fixture.Scalar<int>("SELECT COUNT(*) FROM notify.SimpleLeaveEmailOutbox WHERE OrganizationId=@Org;"));
        var sender = new Sender();
        var results = await Task.WhenAll(fixture.Dispatcher(sender).DispatchOneAsync(default), fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Single(results, value => value);
        Assert.Equal(1, sender.Count);
        Assert.Equal("Sent", await fixture.Status());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task DisabledRecipientIsSuppressedWithoutSending()
    {
        var fixture = await Fixture.CreateAsync(); await fixture.QueueAsync();
        await fixture.Execute("UPDATE auth.Users SET Status='Inactive' WHERE OrganizationId=@Org;");
        var sender = new Sender();
        Assert.True(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Equal(0, sender.Count);
        Assert.Equal("Suppressed", await fixture.Status());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task CurrentGlobalReviewerDoesNotNeedAnAssignedApproverRecord()
    {
        var fixture = await Fixture.CreateAsync();
        var reviewer = await fixture.AddReviewerAsync(global: true);
        await fixture.QueueAsync(reviewer);
        var sender = new Sender();
        Assert.True(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Equal(1, sender.Count);
        Assert.Equal("Sent", await fixture.Status());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task FormerTeamReviewerIsSuppressedAfterReportingAssignmentEnds()
    {
        var fixture = await Fixture.CreateAsync();
        var reviewer = await fixture.AddReviewerAsync(global: false);
        await fixture.QueueAsync(reviewer);
        await fixture.Execute("UPDATE people.EmployeeManagerAssignments SET EffectiveTo='2001-01-01' WHERE OrganizationId=@Org;");
        var sender = new Sender();
        Assert.True(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Equal(0, sender.Count);
        Assert.Equal("Suppressed", await fixture.Status());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task TeamEligibilityUsesTheCurrentOrganizationLocalDate()
    {
        var fixture = await Fixture.CreateAsync();
        fixture.Clock.Set(new DateTimeOffset(2026, 11, 28, 18, 30, 0, TimeSpan.Zero)); // 29 November in Nepal
        var reviewer = await fixture.AddReviewerAsync(global: false, new DateTime(2026, 11, 29));
        await fixture.QueueAsync(reviewer);
        var sender = new Sender();
        Assert.True(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Equal(1, sender.Count);
        Assert.Equal("Sent", await fixture.Status());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ReviewerNotificationIsSuppressedAfterRequestDecision()
    {
        var fixture = await Fixture.CreateAsync();
        var reviewer = await fixture.AddReviewerAsync(global: true);
        await fixture.QueueAsync(reviewer);
        await fixture.Execute("UPDATE [leave].SimpleRequests SET Status='Approved' WHERE OrganizationId=@Org AND Id=@Request;");
        var sender = new Sender();
        Assert.True(await fixture.Dispatcher(sender).DispatchOneAsync(default));
        Assert.Equal(0, sender.Count);
        Assert.Equal("Suppressed", await fixture.Status());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ProviderFailureRetriesAndBecomesDurableFailureAtBoundedLimit()
    {
        var fixture = await Fixture.CreateAsync(); await fixture.QueueAsync();
        var sender = new Sender { Fail = true }; var dispatcher = fixture.Dispatcher(sender);
        for (var attempt = 1; attempt <= LeaveEmailDispatcher.MaximumAttempts; attempt++)
        {
            Assert.True(await dispatcher.DispatchOneAsync(default));
            Assert.Equal(attempt == LeaveEmailDispatcher.MaximumAttempts ? "Failed" : "Pending", await fixture.Status());
            fixture.Clock.Advance(TimeSpan.FromHours(2));
        }
        Assert.False(await dispatcher.DispatchOneAsync(default));
        Assert.Equal(LeaveEmailDispatcher.MaximumAttempts, sender.Count);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ExpiredClaimCannotOverwriteAReclaimedDeliveryOutcome()
    {
        var fixture = await Fixture.CreateAsync(); await fixture.QueueAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abandonedSender = new Sender { BeforeSend = async () => { started.SetResult(); await release.Task; }, Fail = true };
        var abandoned = fixture.Dispatcher(abandonedSender).DispatchOneAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            fixture.Clock.Advance(TimeSpan.FromSeconds(61));
            Assert.True(await fixture.Dispatcher(new Sender()).DispatchOneAsync(default));
        }
        finally { release.SetResult(); }
        Assert.True(await abandoned);
        Assert.Equal("Sent", await fixture.Status());
        Assert.Equal(2, await fixture.Scalar<int>("SELECT AttemptCount FROM notify.SimpleLeaveEmailOutbox WHERE OrganizationId=@Org;"));
    }

    private sealed class Sender : ILeaveEmailSender
    {
        private int count;
        public int Count => count;
        public bool Fail { get; init; }
        public Func<Task>? BeforeSend { get; init; }
        public async Task SendAsync(LeaveEmailMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            if (BeforeSend is not null) await BeforeSend();
            if (Fail) throw new IOException("Simulated provider failure; never logged by dispatcher.");
        }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset value = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => value;
        public void Advance(TimeSpan duration) => value += duration;
        public void Set(DateTimeOffset instant) => value = instant;
    }
    private sealed class Fixture
    {
        private readonly string connectionString;
        private readonly Guid organization = Guid.NewGuid();
        private readonly Guid user = Guid.NewGuid();
        private readonly Guid request = Guid.NewGuid();
        public Clock Clock { get; } = new();
        private Fixture(string connection) => connectionString = connection;
        public static async Task<Fixture> CreateAsync()
        {
            var connection = Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING")!;
            if (new SqlConnectionStringBuilder(connection).InitialCatalog != "SparklingGlamHrms_Tests") throw new InvalidOperationException("Dedicated SQL test database required.");
            var fixture = new Fixture(connection);
            await fixture.Execute("""
                DECLARE @Employee uniqueidentifier=NEWID(),@Role uniqueidentifier=NEWID();
                INSERT org.Organizations(Id,Code,Name,TimeZoneId,Currency,Status) VALUES(@Org,CONVERT(varchar(36),@Org),'Leave delivery test','Asia/Kathmandu','NPR','Active');
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
                VALUES(@User,@Org,'leave-delivery@example.invalid','LEAVE-DELIVERY@EXAMPLE.INVALID','Delivery test','Employee','Active',1);
                INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
                VALUES(@Employee,@Org,@User,'DELIVERY','Delivery','Test','leave-delivery@example.invalid','2000-01-01','Active');
                UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
                INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(@Role,@Org,'DeliveryEmployee','Delivery employee');
                INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@User,@Role);
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,@Role,Id FROM auth.Permissions WHERE Code='leave.read.own';
                INSERT [leave].SimpleRequests(Id,OrganizationId,EmployeeId,StartDate,EndDate,DayPart,RequestedDays,Reason,Status,WarningsJson,IdempotencyKey,PayloadHash)
                VALUES(@Request,@Org,@Employee,'2026-11-28','2026-11-28','Full',1,'Private test reason','Pending','[]',NEWID(),REPLICATE('b',64));
                """);
            return fixture;
        }
        public async Task<Guid> AddReviewerAsync(bool global, DateTime? from = null)
        {
            var reviewer = Guid.NewGuid(); var manager = Guid.NewGuid();
            await Execute("""
                DECLARE @Role uniqueidentifier=NEWID();
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
                VALUES(@Reviewer,@Org,@Email,@Normalized,'Delivery reviewer','Employee','Active',1);
                INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
                VALUES(@Manager,@Org,@Reviewer,@Code,'Delivery','Reviewer',@Email,'2000-01-01','Active');
                UPDATE auth.Users SET EmployeeId=@Manager WHERE OrganizationId=@Org AND Id=@Reviewer;
                INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(@Role,@Org,@Code,'Delivery reviewer');
                INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@Reviewer,@Role);
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
                SELECT @Org,@Role,Id FROM auth.Permissions WHERE Code IN ('leave.request.approve',@Scope);
                IF @Global=0 INSERT people.EmployeeManagerAssignments(Id,OrganizationId,EmployeeId,ManagerEmployeeId,EffectiveFrom,CreatedByUserId)
                SELECT NEWID(),@Org,EmployeeId,@Manager,@From,@User FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;
                """, new { Reviewer = reviewer, Manager = manager, Email = $"reviewer-{reviewer:N}@example.invalid", Normalized = $"REVIEWER-{reviewer:N}@EXAMPLE.INVALID".ToUpperInvariant(), Code = reviewer.ToString("N"), Scope = global ? "leave.read.all" : "leave.read.team", Global = global, From = from ?? new DateTime(2000, 1, 1) });
            return reviewer;
        }
        public async Task QueueAsync(Guid? recipient = null)
        {
            await using var c = new SqlConnection(connectionString); await c.OpenAsync(); await using var tx = await c.BeginTransactionAsync();
            await new LeaveNotificationOutbox(Clock).QueueAsync(c, tx, organization, request, recipient ?? user, "request:" + request.ToString("N") + ":submitted", default);
            await tx.CommitAsync();
        }
        public LeaveEmailDispatcher Dispatcher(ILeaveEmailSender sender)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Hrms"] = connectionString }).Build();
            return new(new SqlConnectionFactory(config), Options.Create(new AuthOptions { OrganizationId = organization }), sender, Clock, NullLogger<LeaveEmailDispatcher>.Instance);
        }
        public async Task Execute(string sql, object? extra = null)
        {
            await using var c = new SqlConnection(connectionString);
            var args = new DynamicParameters(extra); args.Add("Org", organization); args.Add("User", user); args.Add("Request", request);
            await c.ExecuteAsync(sql, args);
        }
        public async Task<T> Scalar<T>(string sql)
        {
            await using var c = new SqlConnection(connectionString);
            return (await c.ExecuteScalarAsync<T>(sql, new { Org = organization }))!;
        }
        public Task<string> Status() => Scalar<string>("SELECT Status FROM notify.SimpleLeaveEmailOutbox WHERE OrganizationId=@Org;");
    }
}
