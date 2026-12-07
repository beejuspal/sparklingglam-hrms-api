using HRMS.Api.Features.Attendance;

namespace HRMS.IntegrationTests;

public sealed class OfficeHoursTests
{
    [Theory]
    [InlineData("09:00", "17:00", true)]
    [InlineData("", "17:00", false)]
    [InlineData("09:00", "", false)]
    [InlineData("9:00", "17:00", false)]
    [InlineData("17:00", "09:00", false)]
    [InlineData("09:00", "09:00", false)]
    [InlineData("09:00", "25:00", false)]
    public void ConfigurationRequiresExplicitSameDayOfficeHours(string start, string end, bool valid)
    {
        Assert.Equal(valid, new BasicAttendanceOptions { OfficeStartTime = start, OfficeEndTime = end }.IsValid());
    }

    [Fact]
    public void NepalBoundariesAreConvertedFromOrganizationLocalTimeToUtc()
    {
        var settings = new BasicAttendanceOptions { OfficeStartTime = "09:00", OfficeEndTime = "17:00" };
        var day = new DateTime(2026, 11, 27);
        Assert.Equal(new DateTime(2026, 11, 27, 3, 15, 0, DateTimeKind.Utc), settings.StartUtc(day, "Asia/Kathmandu"));
        Assert.Equal(new DateTime(2026, 11, 27, 11, 15, 0, DateTimeKind.Utc), settings.EndUtc(day, "Asia/Kathmandu"));
    }
}

