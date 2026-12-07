using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Users;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

public sealed class UserManagementTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OnlyUsersManageCanListOrCreateAccounts()
    {
        var f = await Fixture.CreateAsync();
        var list = await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.ListAsync(f.Hr, default));
        Assert.Equal(403, list.Status);
        var create = await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.CreateAsync(f.Hr, new(f.Email("x"), "X", ["Finance"], Key()), default));
        Assert.Equal(403, create.Status);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task CreateIsIdempotentRejectsDuplicateEmailAndKeepsEmployeeRolesOnPeople()
    {
        var f = await Fixture.CreateAsync();
        var key = Key();
        var created = await f.Users.CreateAsync(f.Super, new(f.Email("finance"), "Finance Officer", ["Finance"], key), default);
        Assert.Equal(("Administrator", "Active", true), (created.AccountKind, created.Status, created.IsActive));
        Assert.Equal(["Finance"], created.Roles);
        Assert.Equal(created.Id, (await f.Users.CreateAsync(f.Super, new(f.Email("finance"), "Finance Officer", ["Finance"], key), default)).Id);

        var duplicate = await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.CreateAsync(f.Super, new(f.Email("finance").ToUpperInvariant(), "Again", ["Finance"], Key()), default));
        Assert.Equal(409, duplicate.Status);
        var employeeRole = await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.CreateAsync(f.Super, new(f.Email("staff"), "Staff", ["Employee"], Key()), default));
        Assert.Equal(400, employeeRole.Status);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthenticationAuditLogs WHERE OrganizationId=@Org AND Action='UserCreated';"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SuperAdminCannotRemoveThemselvesAndTheLastSuperAdminStays()
    {
        var f = await Fixture.CreateAsync();
        var self = await f.Users.ListAsync(f.Super, default);
        var me = self.Single(item => item.Id == f.Super.Id);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.ChangeRolesAsync(f.Super, me.Id, new(["AdminHR"], me.Version), default))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.ChangeStatusAsync(f.Super, me.Id, new(false, me.Version), default))).Status);

        // Another holder of users.manage still cannot remove the only active SuperAdmin.
        var last = await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.ChangeStatusAsync(f.OtherManager, me.Id, new(false, me.Version), default));
        Assert.Equal("last_super_admin", last.Code);
        Assert.Equal("Active", await f.ScalarAsync<string>("SELECT Status FROM auth.Users WHERE OrganizationId=@Org AND Id=@Super;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RoleAndStatusChangesRevokeSessionsAndAreAudited()
    {
        var f = await Fixture.CreateAsync();
        var account = await f.Users.CreateAsync(f.Super, new(f.Email("hr2"), "Second HR", ["AdminHR"], Key()), default);
        await f.OpenSessionAsync(account.Id);
        var before = await f.ScalarAsync<long>("SELECT SecurityVersion FROM auth.Users WHERE Id=@User;", new { User = account.Id });

        var changed = await f.Users.ChangeRolesAsync(f.Super, account.Id, new(["AdminHR", "Finance"], account.Version), default);
        Assert.Equal(["AdminHR", "Finance"], changed.Roles);
        Assert.Equal(before + 1, await f.ScalarAsync<long>("SELECT SecurityVersion FROM auth.Users WHERE Id=@User;", new { User = account.Id }));
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE UserId=@User AND RevokedAtUtc IS NULL;", new { User = account.Id }));
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.Id=t.UserSessionId WHERE s.UserId=@User AND t.Status='Active';", new { User = account.Id }));

        var stale = await Assert.ThrowsAsync<PeopleFailure>(() => f.Users.ChangeStatusAsync(f.Super, account.Id, new(false, account.Version), default));
        Assert.Equal(409, stale.Status);
        var blocked = await f.Users.ChangeStatusAsync(f.Super, account.Id, new(false, changed.Version), default);
        Assert.Equal(("Blocked", false), (blocked.Status, blocked.IsActive));
        var active = await f.Users.ChangeStatusAsync(f.Super, account.Id, new(true, blocked.Version), default);
        Assert.Equal(("Active", true), (active.Status, active.IsActive));
        Assert.Equal(["UserActivated", "UserCreated", "UserDeactivated", "UserRolesChanged"],
            (await f.QueryAsync<string>("SELECT Action FROM auth.AuthenticationAuditLogs WHERE OrganizationId=@Org AND UserId=@User ORDER BY Action;", new { User = account.Id })).ToArray());
    }

    private static string Key() => Guid.NewGuid().ToString();

    private sealed class Fixture
    {
        private readonly string connection;
        private readonly Guid org = Guid.NewGuid();
        public MeResponse Super { get; }
        public MeResponse OtherManager { get; }
        public MeResponse Hr { get; }
        public UserService Users { get; }

        private Fixture(string connection)
        {
            this.connection = connection;
            var session = new SessionInfo(Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow.AddHours(1), "Otp");
            Super = new(Guid.NewGuid(), null, "Super", "super@example.invalid", ["SuperAdmin"], [UserService.Permission], session);
            OtherManager = new(Guid.NewGuid(), null, "Other", "other@example.invalid", ["Finance"], [UserService.Permission], session);
            Hr = new(Guid.NewGuid(), null, "HR", "hr@example.invalid", ["AdminHR"], ["employees.create", "salary.manage"], session);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Hrms"] = connection }).Build();
            Users = new(new SqlConnectionFactory(config), Options.Create(new AuthOptions { OrganizationId = org }), TimeProvider.System);
        }

        public string Email(string name) => $"{name}-{org:N}@example.invalid";

        public static async Task<Fixture> CreateAsync()
        {
            var value = Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING")!;
            if (new SqlConnectionStringBuilder(value).InitialCatalog != "SparklingGlamHrms_Tests") throw new InvalidOperationException("Dedicated SQL test database required.");
            Assert.True(HRMS.DbMigrator.MigrationRunner.Build(value).PerformUpgrade().Successful, "Test database migration failed; diagnostics withheld.");
            var f = new Fixture(value);
            await f.ExecuteAsync("""
                INSERT org.Organizations(Id,Code,Name,TimeZoneId,Currency,Status) VALUES(@Org,CONVERT(varchar(36),@Org),'User test','Asia/Kathmandu','NPR','Active');
                INSERT auth.Roles(Id,OrganizationId,Code,Name,IsSystem) SELECT NEWID(),@Org,v.Code,v.Code,1 FROM (VALUES('SuperAdmin'),('AdminHR'),('Finance'),('Manager'),('Employee')) v(Code);
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
                VALUES(@Super,@Org,CONCAT('super-',@Org,'@example.invalid'),UPPER(CONCAT('super-',@Org,'@example.invalid')),'Super','Administrator','Active',1);
                INSERT auth.UserRoles(OrganizationId,UserId,RoleId) SELECT @Org,@Super,Id FROM auth.Roles WHERE OrganizationId=@Org AND Code='SuperAdmin';
                """);
            return f;
        }

        public async Task OpenSessionAsync(Guid user)
        {
            var session = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT auth.UserSessions(Id,OrganizationId,UserId,FamilyId,SecurityVersion,AuthMethod,AuthenticatedAtUtc,LastActivityAtUtc,IdleExpiresAtUtc,AbsoluteExpiresAtUtc)
                SELECT @Session,@Org,@User,@Session,SecurityVersion,'email-otp',SYSUTCDATETIME(),SYSUTCDATETIME(),DATEADD(hour,1,SYSUTCDATETIME()),DATEADD(hour,8,SYSUTCDATETIME()) FROM auth.Users WHERE Id=@User;
                INSERT auth.RefreshTokens(Id,OrganizationId,UserSessionId,TokenHash,Status,ExpiresAtUtc,CreatedAtUtc)
                VALUES(NEWID(),@Org,@Session,CRYPT_GEN_RANDOM(32),'Active',DATEADD(hour,8,SYSUTCDATETIME()),SYSUTCDATETIME());
                """, new { Session = session, User = user });
        }

        public async Task<T> ScalarAsync<T>(string sql, object? extra = null)
        {
            await using var c = new SqlConnection(connection);
            return (await c.ExecuteScalarAsync<T>(sql, Args(extra)))!;
        }

        public async Task<IEnumerable<T>> QueryAsync<T>(string sql, object? extra = null)
        {
            await using var c = new SqlConnection(connection);
            return await c.QueryAsync<T>(sql, Args(extra));
        }

        private async Task ExecuteAsync(string sql, object? extra = null)
        {
            await using var c = new SqlConnection(connection);
            await c.ExecuteAsync(sql, Args(extra));
        }

        private DynamicParameters Args(object? extra)
        {
            var args = new DynamicParameters(extra);
            args.Add("Org", org); args.Add("Super", Super.Id);
            return args;
        }
    }
}
