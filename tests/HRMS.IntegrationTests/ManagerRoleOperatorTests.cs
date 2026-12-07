using HRMS.Infrastructure.EmployeeAdministration;
using Microsoft.Data.SqlClient;

namespace HRMS.IntegrationTests;

public sealed class ManagerRoleOperatorTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AssigningManagerRevokesExistingSessionsAndPendingCodesAndReplayDoesNotBumpVersion()
    {
        await using var fixture = await CreateAsync();
        await fixture.LoginAsync();
        await fixture.BackdateRequestsAsync();
        _ = await fixture.IssueAsync();
        var before = await SecurityVersionAsync(fixture);
        Assert.True(await ApplyAsync(fixture, true));
        Assert.Equal(before + 1, await SecurityVersionAsync(fixture));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND r.Code='Manager';", new { User = fixture.UserId }));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org AND RevokedAtUtc IS NULL;"));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.RefreshTokens WHERE OrganizationId=@Org AND Status='Active';"));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.LoginOtps WHERE OrganizationId=@Org AND Status='Active';"));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND EncryptedPayload IS NOT NULL;"));
        Assert.False(await ApplyAsync(fixture, true));
        Assert.Equal(before + 1, await SecurityVersionAsync(fixture));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthenticationAuditLogs WHERE OrganizationId=@Org AND Action='OperatorManagerRoleChanged';"));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND p.Code IN ('salary.manage','payroll.generate','payroll.approve','payroll.finalize','auth.permissions.manage');", new { User = fixture.UserId }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RemovingManagerIsAllowedAfterOffboardingAndPreservesEmployeeRole()
    {
        await using var fixture = await CreateAsync();
        Assert.True(await ApplyAsync(fixture, true));
        await fixture.ExecuteAsync("UPDATE auth.Users SET Status='Inactive',IsEmploymentEligible=0 WHERE OrganizationId=@Org AND Id=@User; UPDATE people.Employees SET Status='Inactive' WHERE OrganizationId=@Org AND UserId=@User;", new { User = fixture.UserId });
        Assert.True(await ApplyAsync(fixture, false));
        Assert.False(await ApplyAsync(fixture, false));
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND r.Code='Employee';", new { User = fixture.UserId }));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND r.Code='Manager';", new { User = fixture.UserId }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AdministratorAndFutureEmployeeCannotAcquireManagerThroughOperatorCommand()
    {
        foreach (var change in new[]
        {
            "UPDATE auth.Users SET AccountKind='Administrator' WHERE OrganizationId=@Org AND Id=@User;",
            "UPDATE people.Employees SET JoiningDate='9998-01-01' WHERE OrganizationId=@Org AND UserId=@User;"
        })
        {
            await using var fixture = await CreateAsync();
            await fixture.ExecuteAsync(change, new { User = fixture.UserId });
            await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(fixture, true));
            Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND r.Code='Manager';", new { User = fixture.UserId }));
        }
    }

    private static Task<long> SecurityVersionAsync(AuthFixture fixture) => fixture.ScalarAsync<long>("SELECT SecurityVersion FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = fixture.UserId });
    private static async Task<bool> ApplyAsync(AuthFixture fixture, bool enabled)
    {
        await using var connection = new SqlConnection(Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING"));
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var changed = await ManagerRoleOperator.ApplyAsync(connection, transaction, fixture.OrganizationId, fixture.Email.ToUpperInvariant(), enabled, DateTime.UtcNow, CancellationToken.None);
        await transaction.CommitAsync();
        return changed;
    }
    private static async Task<AuthFixture> CreateAsync()
    {
        var fixture = await AuthFixture.CreateAsync();
        await fixture.ExecuteAsync("""
            DECLARE @Employee uniqueidentifier=NEWID(), @Manager uniqueidentifier=NEWID();
            INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Employee,@Org,@User,@Code,'Manager','Test',@Email,'2000-01-01','Active');
            UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
            INSERT auth.Roles(Id,OrganizationId,Code,Name,IsSystem) VALUES(@Manager,@Org,'Manager','Manager',1);
            INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
            SELECT @Org,@Manager,Id FROM auth.Permissions WHERE Code IN ('employees.read.own','employees.read.team','leave.request.approve','attendance.correction.approve');
            """, new { User = fixture.UserId, Email = fixture.Email, Code = Guid.NewGuid().ToString("N") });
        return fixture;
    }
}
