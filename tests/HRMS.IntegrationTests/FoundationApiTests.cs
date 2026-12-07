using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.System.GetStatus;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HRMS.IntegrationTests;

public sealed class FoundationApiTests
{
    private static WebApplicationFactory<StatusResponse> Factory(string environment = "Development") =>
        new WebApplicationFactory<StatusResponse>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(AuthTestSettings.Create()));
        });

    [Fact]
    public async Task StatusContractStatesPasswordlessAuthentication()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/api/v1/system/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var status = await response.Content.ReadFromJsonAsync<StatusResponse>();
        Assert.Equal(new StatusResponse("SparklingGlam HRMS API", "1.0.0", "email-otp"), status);
        Assert.Matches("^[0-9a-f]{32}$", Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task LivenessDoesNotRequireDatabaseButReadinessDoes()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        using var live = await client.GetAsync("/health/live");
        using var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("{\"status\":\"Unhealthy\"}", await ready.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/v1/employees")]
    [InlineData("/api/v1/calendars")]
    [InlineData("/api/v1/holidays")]
    [InlineData("/api/v1/leave/policies")]
    [InlineData("/api/v1/leave/period-locks")]
    public async Task FutureBusinessEndpointsAreNotExposed(string path)
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("application/problem+json", response.Content.Headers.ContentType?.ToString());
    }

    [Theory]
    [InlineData("/api/v1/scheduling/shifts")]
    [InlineData("/api/v1/calendar/metadata")]
    [InlineData("/api/v1/calendar/convert?bs=2082-01-01")]
    [InlineData("/api/v1/leave/requests")]
    [InlineData("/api/v1/leave/me/balances")]
    [InlineData("/api/v1/payroll/runs")]
    [InlineData("/api/v1/payroll/payslips/me")]
    [InlineData("/api/v1/users")]
    public async Task SchedulingAndCalendarEndpointsRequireAuthentication(string path)
    {
        await using var factory = Factory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OpenApiIsDevelopmentOnly()
    {
        await using var factory = Factory("Production");
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/html")]
    public async Task ExceptionResponseNeverExposesDetailsEvenWithUnsupportedAccept(string accept)
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddTransient<IStartupFilter, SentinelExceptionFilter>()));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        using var response = await client.GetAsync("/__test/throw");
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains("An unexpected error occurred.", body);
        Assert.DoesNotContain("sentinel-secret", body);
        Assert.Contains("correlationId", body);
        Assert.Matches("^[0-9a-f]{32}$", Assert.Single(response.Headers.GetValues("X-Correlation-ID")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
    }

    private sealed class SentinelExceptionFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Run(_ => throw new InvalidOperationException("sentinel-secret"));
        };
    }
}
