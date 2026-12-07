using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.People;

namespace HRMS.IntegrationTests;

public sealed class PeopleCrudTests
{
    private const string Base = "/api/v1/people";
    private static async Task<AuthFixture> AdminAsync()
    {
        var fixture = await AuthFixture.CreateAsync();
        await fixture.ExecuteAsync("INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p WHERE r.OrganizationId=@Org AND p.Code IN ('employees.read','employees.create','employees.update');");
        await fixture.LoginAsync(); return fixture;
    }
    private static EmployeeInput Input(string code, string? version = null) => new(code, "Test", "Person", $"{code}@example.invalid", "+977-123456", "2020-01-01", null, "Active", version, new("Contact", "Sibling", "+977-4444"));
    private static async Task<T> PostAsync<T>(AuthFixture f, string path, object input)
    {
        using var response = await f.Browser.PostAsync(Base + path, input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task LookupUpdatesUseRowVersionAndDepartmentCyclesAreRejected()
    {
        await using var f = await AdminAsync();
        var a = await PostAsync<LookupItem>(f, "/lookups/departments", new LookupInput("A", "Department A", true));
        var b = await PostAsync<LookupItem>(f, "/lookups/departments", new LookupInput("B", "Department B", true, a.Id));
        using var cycle = await f.Browser.PostAsync(Base + $"/lookups/departments/{a.Id}", new LookupInput("A", "Department A", true, b.Id, Version: a.Version));
        Assert.Equal(HttpStatusCode.Conflict, cycle.StatusCode);
        var updated = await PostAsync<LookupItem>(f, $"/lookups/departments/{a.Id}", new LookupInput("A", "Renamed", false, Version: a.Version));
        Assert.NotEqual(a.Version, updated.Version); Assert.False(updated.IsActive);
        using var stale = await f.Browser.PostAsync(Base + $"/lookups/departments/{a.Id}", new LookupInput("A", "Lost update", true, Version: a.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var foreignParent = await f.Browser.PostAsync(Base + "/lookups/departments", new LookupInput("C", "Unknown parent", true, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.BadRequest, foreignParent.StatusCode);
        using var duplicate = await f.Browser.PostAsync(Base + "/lookups/departments", new LookupInput("a", "Duplicate", true));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OnboardingLinksAccountSearchEscapesWildcardsAndCompetingUpdatesHaveOneWinner()
    {
        await using var f = await AdminAsync();
        var employee = await PostAsync<EmployeeItem>(f, "/employees", Input("PEOPLE-1"));
        Assert.NotNull(employee.UserId); Assert.Equal("Contact", employee.EmergencyContact!.Name);
        Assert.Equal(employee.Id, await f.ScalarAsync<Guid>("SELECT EmployeeId FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = employee.UserId }));
        Assert.Equal("Employee", await f.ScalarAsync<string>("SELECT AccountKind FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = employee.UserId }));
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND r.Code='Employee';", new { User = employee.UserId }));
        using var search = await f.Browser.GetAsync(Base + "/employees?scope=all&search=PEOPLE&page=1&pageSize=1");
        var page = (await search.Content.ReadFromJsonAsync<EmployeePage>())!;
        Assert.Equal(1, page.Total); Assert.Single(page.Items);
        using var escaped = await f.Browser.GetAsync(Base + "/employees?scope=all&search=%25");
        Assert.Empty((await escaped.Content.ReadFromJsonAsync<EmployeePage>())!.Items);
        using var duplicateEmail = await f.Browser.PostAsync(Base + "/employees", Input("OTHER") with { WorkEmail = employee.WorkEmail });
        Assert.Equal(HttpStatusCode.Conflict, duplicateEmail.StatusCode);
        using var unknown = await f.Browser.PostAsync(Base + "/employees", Input("DATE") with { JoiningDate = "9999-12-31" });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        using var other = f.Browser.Clone();
        var results = await Task.WhenAll(f.Browser.PostAsync(Base + $"/employees/{employee.Id}", Input("PEOPLE-1", employee.Version) with { FirstName = "Winner A" }), other.PostAsync(Base + $"/employees/{employee.Id}", Input("PEOPLE-1", employee.Version) with { FirstName = "Winner B" }));
        try { Assert.Single(results, result => result.StatusCode == HttpStatusCode.OK); Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict); }
        finally { foreach (var result in results) result.Dispose(); }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task EmploymentSuccessorClosesPredecessorAndInvalidOverlapRollsBack()
    {
        await using var f = await AdminAsync();
        var employee = await PostAsync<EmployeeItem>(f, "/employees", Input("HISTORY"));
        var department = await PostAsync<LookupItem>(f, "/lookups/departments", new LookupInput("D", "Department", true));
        var designation = await PostAsync<LookupItem>(f, "/lookups/designations", new LookupInput("D", "Designation", true));
        var location = await PostAsync<LookupItem>(f, "/lookups/locations", new LookupInput("L", "Location", true, Address: "Kathmandu"));
        var first = new EmploymentInput(department.Id, designation.Id, location.Id, "Permanent", "2020-01-01", null, employee.Version);
        employee = await PostAsync<EmployeeItem>(f, $"/employees/{employee.Id}/employment", first);
        employee = await PostAsync<EmployeeItem>(f, $"/employees/{employee.Id}/employment", first with { EffectiveFrom = "2021-01-01", Version = employee.Version });
        using var overlap = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}/employment", first with { EffectiveFrom = "2020-06-01", EffectiveTo = "2022-01-01", Version = employee.Version });
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        using var historyResponse = await f.Browser.GetAsync(Base + $"/employees/{employee.Id}/assignments");
        var history = (await historyResponse.Content.ReadFromJsonAsync<AssignmentsResponse>())!;
        Assert.Equal(2, history.Employment.Length);
        Assert.Equal("2021-01-01", history.Employment.Single(item => item.EffectiveFrom == "2020-01-01").EffectiveTo);
        employee = await PostAsync<EmployeeItem>(f, $"/employees/{employee.Id}/employment/{history.Employment[0].Id}/end", new EndAssignmentInput("2023-01-01", employee.Version));
        using var dates = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}", Input("HISTORY", employee.Version) with { JoiningDate = "2022-01-01" });
        Assert.Equal(HttpStatusCode.Conflict, dates.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task FutureOverlappingManagerCycleIsRejectedButNonoverlappingHierarchyIsAllowed()
    {
        await using var f = await AdminAsync();
        var a = await PostAsync<EmployeeItem>(f, "/employees", Input("MANAGER-A"));
        var b = await PostAsync<EmployeeItem>(f, "/employees", Input("MANAGER-B"));
        a = await PostAsync<EmployeeItem>(f, $"/employees/{a.Id}/manager", new ManagerInput(b.Id, "2030-01-01", "2031-01-01", a.Version));
        using var cycle = await f.Browser.PostAsync(Base + $"/employees/{b.Id}/manager", new ManagerInput(a.Id, "2030-06-01", "2032-01-01", b.Version));
        Assert.Equal(HttpStatusCode.Conflict, cycle.StatusCode);
        b = await PostAsync<EmployeeItem>(f, $"/employees/{b.Id}/manager", new ManagerInput(a.Id, "2031-01-01", "2032-01-01", b.Version));
        using var self = await f.Browser.PostAsync(Base + $"/employees/{b.Id}/manager", new ManagerInput(b.Id, "2032-01-01", null, b.Version));
        Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT COUNT(*) FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ApproversRequireCurrentPermissionRejectSelfAndPreserveNonoverlappingHistory()
    {
        await using var f = await AdminAsync();
        var employee = await PostAsync<EmployeeItem>(f, "/employees", Input("APPROVAL"));
        var request = new ApproverInput(f.UserId, "Leave", "2020-01-01", "2022-01-01", employee.Version);
        using var missingPermission = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}/approver", request);
        Assert.Equal(HttpStatusCode.BadRequest, missingPermission.StatusCode);
        await f.ExecuteAsync("INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p WHERE r.OrganizationId=@Org AND p.Code='leave.request.approve';");
        employee = await PostAsync<EmployeeItem>(f, $"/employees/{employee.Id}/approver", request);
        using var self = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}/approver", request with { ApproverUserId = employee.UserId!.Value, EffectiveFrom = "2022-01-01", EffectiveTo = null, Version = employee.Version });
        Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        using var overlap = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}/approver", request with { EffectiveFrom = "2021-01-01", EffectiveTo = "2023-01-01", Version = employee.Version });
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        using var crossOrg = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}/approver", request with { ApproverUserId = Guid.NewGuid(), EffectiveFrom = "2022-01-01", EffectiveTo = null, Version = employee.Version });
        Assert.Equal(HttpStatusCode.BadRequest, crossOrg.StatusCode);
        var inactiveEmployee = await PostAsync<EmployeeItem>(f, "/employees", Input("INACTIVE-APPROVER") with { Status = "Inactive" });
        using var inactive = await f.Browser.PostAsync(Base + $"/employees/{employee.Id}/approver", request with { ApproverUserId = inactiveEmployee.UserId!.Value, EffectiveFrom = "2022-01-01", EffectiveTo = null, Version = employee.Version });
        Assert.Equal(HttpStatusCode.BadRequest, inactive.StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM people.ApprovalAssignments WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task HrCannotRedirectPrivilegedMailboxButCanOffboardAndCannotUnblockAccounts()
    {
        await using var f = await AdminAsync();
        var finance = await PostAsync<EmployeeItem>(f, "/employees", Input("FINANCE"));
        await f.ExecuteAsync("INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(@Role,@Org,'Finance','Finance'); INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@User,@Role);", new { Role = Guid.NewGuid(), User = finance.UserId });
        using var takeover = await f.Browser.PostAsync(Base + $"/employees/{finance.Id}", Input("FINANCE", finance.Version) with { WorkEmail = "attacker@example.invalid" });
        Assert.Equal(HttpStatusCode.Forbidden, takeover.StatusCode);
        Assert.Equal(finance.WorkEmail, await f.ScalarAsync<string>("SELECT Email FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = finance.UserId }));
        var edited = await PostAsync<EmployeeItem>(f, $"/employees/{finance.Id}", Input("FINANCE", finance.Version) with { FirstName = "Updated" });
        var offboarded = await PostAsync<EmployeeItem>(f, $"/employees/{finance.Id}", Input("FINANCE", edited.Version) with { Status = "Inactive" });
        Assert.Equal("Inactive", offboarded.Status);
        Assert.Equal("Inactive", await f.ScalarAsync<string>("SELECT Status FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = finance.UserId }));
        var blocked = await PostAsync<EmployeeItem>(f, "/employees", Input("BLOCKED"));
        await f.ExecuteAsync("UPDATE auth.Users SET Status='Blocked',SecurityVersion=SecurityVersion+1 WHERE OrganizationId=@Org AND Id=@User;", new { User = blocked.UserId });
        _ = await PostAsync<EmployeeItem>(f, $"/employees/{blocked.Id}", Input("BLOCKED", blocked.Version) with { FirstName = "Safe update" });
        Assert.Equal("Blocked", await f.ScalarAsync<string>("SELECT Status FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = blocked.UserId }));
    }
}
