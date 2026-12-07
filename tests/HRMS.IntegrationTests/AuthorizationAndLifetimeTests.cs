using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.IntegrationTests;

public sealed class AuthorizationAndLifetimeTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task LiveJwtPrincipalEnforcesRolePermissionAndStrongerAuthenticationPolicies()
    {
        await using var fixture = await AuthFixture.CreateAsync(services => services.AddTransient<IStartupFilter, PolicyRoutes>());
        await fixture.LoginAsync();
        using var own = await fixture.Browser.GetAsync("/__policy/own");
        using var employee = await fixture.Browser.GetAsync("/__policy/employee");
        using var salary = await fixture.Browser.GetAsync("/__policy/salary");
        using var finance = await fixture.Browser.GetAsync("/__policy/finance");
        using var strong = await fixture.Browser.GetAsync("/__policy/strong");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.Equal(HttpStatusCode.OK, employee.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, salary.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, finance.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, strong.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ExistingOtherEmployeeSessionCannotBeListedOrRevoked()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        var other = Guid.NewGuid();
        var session = Guid.NewGuid();
        await fixture.ExecuteAsync("""
            INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
            VALUES(@Other,@Org,@Email,@Normalized,'Other test employee','Employee','Active',1);
            INSERT auth.UserSessions(Id,OrganizationId,UserId,FamilyId,SecurityVersion,AuthMethod,AuthenticatedAtUtc,LastActivityAtUtc,IdleExpiresAtUtc,AbsoluteExpiresAtUtc)
            VALUES(@Session,@Org,@Other,@Session,1,'email-otp',SYSUTCDATETIME(),SYSUTCDATETIME(),DATEADD(hour,24,SYSUTCDATETIME()),DATEADD(day,7,SYSUTCDATETIME()));
            """, new { Other = other, Session = session, Email = $"other-{other:N}@example.invalid", Normalized = $"OTHER-{other:N}@EXAMPLE.INVALID" });
        using var list = await fixture.Browser.GetAsync("/sessions");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.DoesNotContain(session.ToString(), await list.Content.ReadAsStringAsync());
        using var revoke = await fixture.Browser.DeleteAsync($"/sessions/{session}");
        Assert.Equal(HttpStatusCode.NotFound, revoke.StatusCode);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM auth.UserSessions WHERE OrganizationId=@Org AND Id=@Session AND RevokedAtUtc IS NULL;", new { Session = session }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task IdleAndAbsoluteExpiryRejectAccessAndRefreshBeforeJwtExpiry()
    {
        foreach (var absolute in new[] { false, true })
        {
            await using var fixture = await AuthFixture.CreateAsync();
            await fixture.LoginAsync();
            await fixture.ExecuteAsync(absolute ? """
                UPDATE auth.UserSessions SET AuthenticatedAtUtc=DATEADD(day,-8,SYSUTCDATETIME()),
                  AbsoluteExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME()),IdleExpiresAtUtc=DATEADD(second,-2,SYSUTCDATETIME())
                WHERE OrganizationId=@Org;
                """ : "UPDATE auth.UserSessions SET IdleExpiresAtUtc=DATEADD(second,-1,SYSUTCDATETIME()) WHERE OrganizationId=@Org;");
            using var me = await fixture.Browser.GetAsync("/me");
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            await fixture.Browser.CsrfAsync();
            using var refresh = await fixture.Browser.PostAsync("/refresh", new { });
            Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task PollingAndRefreshDoNotExtendIdleButBoundedActivityDoes()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        await fixture.ExecuteAsync("""
            UPDATE auth.UserSessions SET LastActivityAtUtc=DATEADD(minute,-2,SYSUTCDATETIME()),IdleExpiresAtUtc=DATEADD(hour,1,SYSUTCDATETIME())
            WHERE OrganizationId=@Org;
            """);
        var before = await fixture.ScalarAsync<DateTime>("SELECT IdleExpiresAtUtc FROM auth.UserSessions WHERE OrganizationId=@Org;");
        using var me = await fixture.Browser.GetAsync("/me");
        using var refreshed = await fixture.Browser.PostAsync("/refresh", new { });
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, refreshed.StatusCode);
        Assert.Equal(before, await fixture.ScalarAsync<DateTime>("SELECT IdleExpiresAtUtc FROM auth.UserSessions WHERE OrganizationId=@Org;"));
        await fixture.Browser.CsrfAsync();
        using var activity = await fixture.Browser.PostAsync("/activity", new { });
        Assert.Equal(HttpStatusCode.NoContent, activity.StatusCode);
        var after = await fixture.ScalarAsync<DateTime>("SELECT IdleExpiresAtUtc FROM auth.UserSessions WHERE OrganizationId=@Org;");
        Assert.True(after > before);
        Assert.True(after <= await fixture.ScalarAsync<DateTime>("SELECT AbsoluteExpiresAtUtc FROM auth.UserSessions WHERE OrganizationId=@Org;"));
    }

    // These endpoints exist only in the integration-test assembly and never ship in HRMS.Api.
    private sealed class PolicyRoutes : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Run(async context =>
            {
                var policy = context.Request.Path.Value switch
                {
                    "/api/v1/auth/__policy/own" => "permission:attendance.read.own",
                    "/api/v1/auth/__policy/salary" => "permission:salary.manage",
                    "/api/v1/auth/__policy/employee" => "role:Employee",
                    "/api/v1/auth/__policy/finance" => "role:Finance",
                    "/api/v1/auth/__policy/strong" => "StrongAuthentication",
                    _ => null
                };
                if (policy is null) { context.Response.StatusCode = 404; return; }
                if (context.User.Identity?.IsAuthenticated != true) { context.Response.StatusCode = 401; return; }
                var authorization = context.RequestServices.GetRequiredService<IAuthorizationService>();
                var result = await authorization.AuthorizeAsync(context.User, null, policy);
                context.Response.StatusCode = result.Succeeded ? 200 : 403;
            });
        };
    }
}
