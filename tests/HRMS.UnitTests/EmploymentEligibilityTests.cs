using HRMS.Infrastructure.Authentication;

namespace HRMS.UnitTests;

public sealed class EmploymentEligibilityTests
{
    [Theory]
    [InlineData("2026-11-26T18:14:59Z", "2026-11-27", null, false)]
    [InlineData("2026-11-26T18:15:00Z", "2026-11-27", null, true)]
    [InlineData("2026-11-27T18:14:59Z", "2026-11-01", "2026-11-27", true)]
    [InlineData("2026-11-27T18:15:00Z", "2026-11-01", "2026-11-27", false)]
    public void EligibilityUsesOrganizationMidnightAndInclusiveLeavingDate(string utc, string joined, string? left, bool expected)
    {
        Assert.Equal(expected, EmploymentEligibility.IsEligible(DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal), "Asia/Kathmandu", "Active", DateTime.Parse(joined, System.Globalization.CultureInfo.InvariantCulture),
            left is null ? null : DateTime.Parse(left, System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Theory]
    [InlineData("Inactive", "Asia/Kathmandu")]
    [InlineData("Resigned", "Asia/Kathmandu")]
    [InlineData("Active", "Invalid/Zone")]
    public void IneligibleEmploymentOrUnknownTimezoneFailsClosed(string status, string zone)
    {
        Assert.False(EmploymentEligibility.IsEligible(new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc), zone, status, new DateTime(2026, 1, 1), null));
    }

    [Fact]
    public void MissingLinkedEmploymentCannotAuthenticate() =>
        Assert.False(EmploymentEligibility.IsEligible(DateTime.UtcNow, "Asia/Kathmandu", null, null, null));
}
