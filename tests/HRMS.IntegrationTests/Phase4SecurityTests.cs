using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.IntegrationTests;

public sealed class Phase4SecurityTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RoutineHrProfileEditCannotUnblockASecurityBlockedAccount()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await GrantAsync(fixture, "employees.create", "employees.update", "employees.read");
        await fixture.LoginAsync();
        var email = $"blocked-{Guid.NewGuid():N}@example.invalid";
        var input = new EmployeeInput(Guid.NewGuid().ToString("N"), "Blocked", "Employee", email, null, "2000-01-01", null, "Active");
        using var created = await fixture.Browser.PostAsync("/api/v1/people/employees", input);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var employee = (await created.Content.ReadFromJsonAsync<EmployeeItem>())!;
        await fixture.ExecuteAsync("UPDATE auth.Users SET Status='Blocked' WHERE OrganizationId=@Org AND Id=@User;", new { User = employee.UserId });
        using var updated = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee.Id}", input with { Phone = "12345", Version = employee.Version });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("Blocked", await fixture.ScalarAsync<string>("SELECT Status FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = employee.UserId }));
        using var target = fixture.NewBrowser();
        await target.CsrfAsync();
        using var request = await target.PostAsync("/request-otp", new { email });
        Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthEmailDispatches d JOIN auth.LoginOtps o ON o.OrganizationId=d.OrganizationId AND o.Id=d.LoginOtpId WHERE o.OrganizationId=@Org AND o.UserId=@User AND d.EncryptedPayload IS NOT NULL;", new { User = employee.UserId }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task HrCannotTakeOverFinanceOrManagerIdentityByChangingTheirMailbox()
    {
        foreach (var roleCode in new[] { "Finance", "Manager" })
        {
            await using var fixture = await AuthFixture.CreateAsync();
            await GrantAsync(fixture, "employees.read", "employees.update");
            var user = Guid.NewGuid();
            var employee = Guid.NewGuid();
            var originalEmail = $"privileged-{user:N}@example.invalid";
            await fixture.ExecuteAsync("""
                DECLARE @Role uniqueidentifier=NEWID();
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
                VALUES(@User,@Org,@Email,@Normalized,'Privileged employee','Employee','Active',1);
                INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
                VALUES(@Employee,@Org,@User,@Code,'Privileged','Employee',@Email,'2000-01-01','Active');
                UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
                INSERT auth.Roles(Id,OrganizationId,Code,Name,IsSystem) VALUES(@Role,@Org,@RoleCode,@RoleCode,1);
                INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@User,@Role);
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
                SELECT @Org,@Role,Id FROM auth.Permissions WHERE Code=@Permission;
                """, new { User = user, Employee = employee, Email = originalEmail, Normalized = originalEmail.ToUpperInvariant(), Code = employee.ToString("N"), RoleCode = roleCode, Permission = roleCode == "Finance" ? "salary.manage" : "leave.request.approve" });
            await fixture.LoginAsync();
            using var profile = await fixture.Browser.GetAsync($"/api/v1/people/employees/{employee}");
            Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
            var current = (await profile.Content.ReadFromJsonAsync<EmployeeItem>())!;
            var input = new EmployeeInput(current.EmployeeCode, current.FirstName, current.LastName, $"takeover-{Guid.NewGuid():N}@example.invalid", null, current.JoiningDate, null, "Active", current.Version);
            using var takeover = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}", input);
            Assert.Equal(HttpStatusCode.Forbidden, takeover.StatusCode);
            Assert.Equal(originalEmail, await fixture.ScalarAsync<string>("SELECT Email FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = user }));
            Assert.Equal(originalEmail, await fixture.ScalarAsync<string>("SELECT WorkEmail FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Employee = employee }));
            // Legitimate HR offboarding remains possible without changing the privileged login identity.
            using var offboard = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}", input with { WorkEmail = originalEmail, Status = "Inactive" });
            Assert.Equal(HttpStatusCode.OK, offboard.StatusCode);
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OnboardingCreatesOnlyEmployeeAuthorityAndOffboardingAtomicallyRevokesItsSession()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await GrantAsync(fixture, "employees.create", "employees.update", "employees.read");
        await fixture.LoginAsync();
        var email = $"onboard-{Guid.NewGuid():N}@example.invalid";
        var input = new EmployeeInput(Guid.NewGuid().ToString("N"), "New", "Employee", email, null, "2000-01-01", null, "Active");
        using var created = await fixture.Browser.PostAsync("/api/v1/people/employees", input);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var employee = (await created.Content.ReadFromJsonAsync<EmployeeItem>())!;
        Assert.NotNull(employee.UserId);
        using var target = fixture.NewBrowser();
        await target.CsrfAsync();
        using var request = await target.PostAsync("/request-otp", new { email });
        Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        var challenge = (await request.Content.ReadFromJsonAsync<OtpResponse>())!.ChallengeId;
        var cipher = await fixture.ScalarAsync<byte[]>("SELECT EncryptedPayload FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND LoginOtpId=@Challenge;", new { Challenge = challenge });
        var key = await fixture.ScalarAsync<string>("SELECT EncryptionKeyVersion FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND LoginOtpId=@Challenge;", new { Challenge = challenge });
        var code = fixture.Factory.Services.GetRequiredService<AuthCrypto>().DecryptEmail(cipher, key).Code;
        using var verified = await target.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
        Assert.Equal(HttpStatusCode.OK, verified.StatusCode);
        var signedIn = (await verified.Content.ReadFromJsonAsync<VerifyResponse>())!.User;
        Assert.Equal(employee.Id, signedIn.EmployeeId);
        Assert.Equal("Employee", Assert.Single(signedIn.Roles));
        Assert.Contains("employees.read.own", signedIn.Permissions);
        Assert.DoesNotContain("employees.update", signedIn.Permissions);
        Assert.DoesNotContain("salary.manage", signedIn.Permissions);
        Assert.DoesNotContain("payroll.finalize", signedIn.Permissions);
        await target.CsrfAsync();

        using var offboarded = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee.Id}", input with { Status = "Inactive", Version = employee.Version });
        Assert.Equal(HttpStatusCode.OK, offboarded.StatusCode);
        using var deniedAccess = await target.GetAsync("/me");
        await target.CsrfAsync(); // The revoked JWT now has an anonymous antiforgery identity.
        using var deniedRefresh = await target.PostAsync("/refresh", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, deniedAccess.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedRefresh.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org AND UserId=@User AND RevokedAtUtc IS NULL;", new { User = employee.UserId }));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE s.OrganizationId=@Org AND s.UserId=@User AND t.Status='Active';", new { User = employee.UserId }));
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT CONVERT(int,IsEmploymentEligible) FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = employee.UserId }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task EmployeeCannotExpandOwnScopeReadAnotherProfileOrWriteOrganizationRecords()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var ownId = await LinkEmployeeAsync(fixture);
        var otherId = await AddEmployeeAsync(fixture);
        await GrantAsync(fixture, "employees.read.own");
        await fixture.LoginAsync();

        using var own = await fixture.Browser.GetAsync("/api/v1/people/employees?scope=own&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        var body = await own.Content.ReadAsStringAsync();
        Assert.Contains(ownId.ToString(), body);
        Assert.DoesNotContain(otherId.ToString(), body);
        Assert.False(body.Contains("salary", StringComparison.OrdinalIgnoreCase));
        Assert.False(body.Contains("payroll", StringComparison.OrdinalIgnoreCase));
        using var all = await fixture.Browser.GetAsync("/api/v1/people/employees?scope=all");
        using var peer = await fixture.Browser.GetAsync($"/api/v1/people/employees/{otherId}");
        using var assignments = await fixture.Browser.GetAsync($"/api/v1/people/employees/{otherId}/assignments");
        using var write = await fixture.Browser.PostAsync("/api/v1/people/lookups/departments", new { code = "UNAUTHORIZED", name = "Unauthorized department", isActive = true });
        Assert.Equal(HttpStatusCode.Forbidden, all.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, peer.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, assignments.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        var me = await (await fixture.Browser.GetAsync("/me")).Content.ReadFromJsonAsync<MeResponse>();
        Assert.DoesNotContain("salary.manage", me!.Permissions);
        Assert.DoesNotContain("payroll.finalize", me.Permissions);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ManagerReadsOnlyCurrentDirectReportsAndAllScopeStillRequiresExplicitPermission()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var manager = await LinkEmployeeAsync(fixture);
        var report = await AddEmployeeAsync(fixture);
        var unrelated = await AddEmployeeAsync(fixture);
        var future = await AddEmployeeAsync(fixture);
        await GrantAsync(fixture, "employees.read.own", "employees.read.team");
        await fixture.ExecuteAsync("""
            INSERT people.EmployeeManagerAssignments(Id,OrganizationId,EmployeeId,ManagerEmployeeId,EffectiveFrom,CreatedByUserId)
            VALUES(NEWID(),@Org,@Report,@Manager,'2000-01-01',@Actor),
                  (NEWID(),@Org,@Future,@Manager,'9998-01-01',@Actor);
            """, new { Report = report, Manager = manager, Future = future, Actor = fixture.UserId });
        await fixture.LoginAsync();

        using var team = await fixture.Browser.GetAsync("/api/v1/people/employees?scope=team&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, team.StatusCode);
        var body = await team.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(1, document.RootElement.GetProperty("total").GetInt32());
        Assert.Contains(report.ToString(), body);
        Assert.DoesNotContain(unrelated.ToString(), body);
        Assert.DoesNotContain(future.ToString(), body);
        using var currentProfile = await fixture.Browser.GetAsync($"/api/v1/people/employees/{report}");
        using var futureProfile = await fixture.Browser.GetAsync($"/api/v1/people/employees/{future}");
        using var otherProfile = await fixture.Browser.GetAsync($"/api/v1/people/employees/{unrelated}");
        using var expanded = await fixture.Browser.GetAsync("/api/v1/people/employees?scope=all");
        Assert.Equal(HttpStatusCode.OK, currentProfile.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, futureProfile.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, otherProfile.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, expanded.StatusCode);

        // Permissions are loaded from SQL on each authenticated request, never trusted from a request parameter.
        await GrantAsync(fixture, "employees.read");
        using var all = await fixture.Browser.GetAsync("/api/v1/people/employees?scope=all");
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        using var allDocument = JsonDocument.Parse(await all.Content.ReadAsStringAsync());
        Assert.Equal(4, allDocument.RootElement.GetProperty("total").GetInt32());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OrganizationReaderCannotReadForeignEmployeeEvenByKnownIdentifier()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await using var foreign = await AuthFixture.CreateAsync();
        var other = await AddEmployeeAsync(foreign);
        await GrantAsync(fixture, "employees.read");
        await fixture.LoginAsync();
        using var profile = await fixture.Browser.GetAsync($"/api/v1/people/employees/{other}");
        using var assignments = await fixture.Browser.GetAsync($"/api/v1/people/employees/{other}/assignments");
        Assert.Equal(HttpStatusCode.NotFound, profile.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, assignments.StatusCode);
        using var list = await fixture.Browser.GetAsync("/api/v1/people/employees?scope=all");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain(other.ToString(), await list.Content.ReadAsStringAsync());
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task HrMutationStillRequiresAntiforgeryValidation()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await GrantAsync(fixture, "employees.update");
        await fixture.LoginAsync();
        fixture.Browser.Csrf = null;
        using var response = await fixture.Browser.PostAsync("/api/v1/people/lookups/departments", new { code = "CSRF", name = "Blocked request", isActive = true });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM people.Departments WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task LiveEmploymentDatesAndStatusBlockExistingAccessRefreshAndNewDelivery()
    {
        foreach (var change in new[]
        {
            "JoiningDate='9998-01-01'",
            "LeavingDate='2001-01-01'",
            "Status='Inactive'",
            "Status='Resigned'"
        })
        {
            await using var fixture = await AuthFixture.CreateAsync();
            var employee = await LinkEmployeeAsync(fixture);
            await fixture.LoginAsync();
            // Trusted test statements deliberately leave the denormalized account flag unchanged.
            // Authorization must independently check the linked live employment record.
            await fixture.ExecuteAsync($"UPDATE people.Employees SET {change} WHERE OrganizationId=@Org AND Id=@Employee;", new { Employee = employee });
            using var me = await fixture.Browser.GetAsync("/me");
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            await fixture.Browser.CsrfAsync();
            using var refresh = await fixture.Browser.PostAsync("/refresh", new { });
            Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
            await fixture.BackdateRequestsAsync();
            using var request = await fixture.Browser.PostAsync("/request-otp", new { email = fixture.Email });
            Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
            Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND EncryptedPayload IS NOT NULL;"));
        }
    }

    private static async Task GrantAsync(AuthFixture fixture, params string[] permissions)
    {
        // Test-only authority is assigned to this operator alone; newly provisioned employees
        // must never inherit the operator's grants through their shared Employee role.
        await fixture.ExecuteAsync("""
            IF NOT EXISTS(SELECT 1 FROM auth.Roles WHERE OrganizationId=@Org AND Code='Phase4TestAuthority')
                INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(NEWID(),@Org,'Phase4TestAuthority','Test operator');
            INSERT auth.UserRoles(OrganizationId,UserId,RoleId)
            SELECT @Org,@User,Id FROM auth.Roles r WHERE r.OrganizationId=@Org AND r.Code='Phase4TestAuthority'
              AND NOT EXISTS(SELECT 1 FROM auth.UserRoles ur WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND ur.RoleId=r.Id);
            """, new { User = fixture.UserId });
        foreach (var permission in permissions)
            await fixture.ExecuteAsync("""
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
                SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
                WHERE r.OrganizationId=@Org AND r.Code='Phase4TestAuthority' AND p.Code=@Permission
                  AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=@Org AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
                """, new { Permission = permission });
    }

    private static async Task<Guid> LinkEmployeeAsync(AuthFixture fixture)
    {
        var employee = await AddEmployeeAsync(fixture, fixture.UserId);
        await fixture.ExecuteAsync("UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;", new { Employee = employee, User = fixture.UserId });
        return employee;
    }

    private static async Task<Guid> AddEmployeeAsync(AuthFixture fixture, Guid? user = null)
    {
        var id = Guid.NewGuid();
        await fixture.ExecuteAsync("""
            INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Id,@Org,@User,@Code,'Scoped','Employee',@Email,'2000-01-01','Active');
            """, new { Id = id, User = user, Code = id.ToString("N"), Email = user.HasValue ? fixture.Email : $"profile-{id:N}@example.invalid" });
        return id;
    }
}
