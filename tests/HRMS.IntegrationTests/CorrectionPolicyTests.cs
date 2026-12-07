using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.AttendanceCorrections;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.IntegrationTests;

public sealed class CorrectionPolicyTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AuthorizedClientReceivesTheConfiguredPolicyRatherThanFrontendConstants()
    {
        await using var fixture = await AuthFixture.CreateAsync(services => services.Configure<AttendanceCorrectionOptions>(options =>
        { options.WindowDays = 14; options.MaximumSessionHours = 48; }));
        await fixture.LoginAsync();
        using var response = await fixture.Browser.GetAsync("/api/v1/attendance-corrections/policy");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var policy = await response.Content.ReadFromJsonAsync<AttendanceCorrectionOptions>();
        Assert.Equal(14, policy!.WindowDays);
        Assert.Equal(48, policy.MaximumSessionHours);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task MissingPolicyFailsClosedAndDoesNotExposeAnAssumedBusinessDefault()
    {
        await using var fixture = await AuthFixture.CreateAsync(services => services.Configure<AttendanceCorrectionOptions>(options =>
        { options.WindowDays = 0; options.MaximumSessionHours = 0; }));
        await fixture.LoginAsync();
        using var response = await fixture.Browser.GetAsync("/api/v1/attendance-corrections/policy");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task PolicyRequiresACurrentCorrectionPermission()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        await fixture.ExecuteAsync("DELETE rp FROM auth.RolePermissions rp JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE rp.OrganizationId=@Org AND p.Code='attendance.correction.create';");
        using var response = await fixture.Browser.GetAsync("/api/v1/attendance-corrections/policy");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
