using System.Net;
using System.Text.Json;

namespace HRMS.IntegrationTests;

public sealed class CalendarApiTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SignedInUserCanConvertBikramDatesAndRejectInvalidInput()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        await fixture.LoginAsync();
        foreach (var query in new[] { "bs=2082-01-01", "ad=2025-04-14" })
        {
            using var response = await fixture.Browser.GetAsync("/api/v1/calendar/convert?" + query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("2025-04-14", body.RootElement.GetProperty("ad").GetString());
            Assert.Equal("2082-01-01", body.RootElement.GetProperty("bs").GetString());
        }
        foreach (var query in new[] { "", "bs=2082-01-01&ad=2025-04-14", "bs=2082-13-01", "bs=2082-01-99", "bs=2082-1-01", "ad=2025-02-30", "bs=1800-01-01" })
        {
            using var response = await fixture.Browser.GetAsync("/api/v1/calendar/convert?" + query);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var metadata = await fixture.Browser.GetAsync("/api/v1/calendar/metadata");
        Assert.Equal(HttpStatusCode.OK, metadata.StatusCode);
        using var document = JsonDocument.Parse(await metadata.Content.ReadAsStringAsync());
        Assert.Equal(12, document.RootElement.GetProperty("months").GetArrayLength());
        Assert.Equal("Asia/Kathmandu", document.RootElement.GetProperty("timeZoneId").GetString());
    }
}
