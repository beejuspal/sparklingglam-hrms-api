using HRMS.Infrastructure.Scheduling;

namespace HRMS.UnitTests;

public sealed class SchedulingTests
{
    // Independent fixture: Nepal Embassy's published 2082 holiday schedule (government CDN).
    [Theory]
    [InlineData(2082, 1, 1, 2025, 4, 14)]
    [InlineData(2082, 1, 22, 2025, 5, 5)]
    [InlineData(2082, 2, 20, 2025, 6, 3)]
    [InlineData(2082, 4, 30, 2025, 8, 15)]
    [InlineData(2082, 9, 17, 2026, 1, 1)]
    [InlineData(2083, 1, 1, 2026, 4, 14)]
    [InlineData(2083, 2, 15, 2026, 5, 29)]
    public void GovernmentPublishedDatesConvertBothWays(int year, int month, int day, int adYear, int adMonth, int adDay)
    {
        var bs = new BikramDate(year, month, day);
        var ad = new DateOnly(adYear, adMonth, adDay);
        Assert.Equal(ad, BikramSambatCalendar.ToGregorian(bs));
        Assert.Equal(bs, BikramSambatCalendar.FromGregorian(ad));
    }

    [Fact]
    public void EntireSupportedRangeRoundTripsAndMonthBoundariesAreContinuous()
    {
        var start = BikramSambatCalendar.MinGregorian;
        var end = BikramSambatCalendar.MaxGregorian;
        for (var dayNumber = start.DayNumber; dayNumber <= end.DayNumber; dayNumber++)
        {
            var date = DateOnly.FromDayNumber(dayNumber);
            var bs = BikramSambatCalendar.FromGregorian(date);
            Assert.Equal(date, BikramSambatCalendar.ToGregorian(bs));
            Assert.InRange(bs.Day, 1, BikramSambatCalendar.DaysInMonth(bs.Year, bs.Month));
            if (bs.Day == 1 && date > start)
            {
                var previous = BikramSambatCalendar.FromGregorian(date.AddDays(-1));
                Assert.Equal(BikramSambatCalendar.DaysInMonth(previous.Year, previous.Month), previous.Day);
                Assert.Equal(bs.Month == 1 ? 12 : bs.Month - 1, previous.Month);
                Assert.Equal(bs.Month == 1 ? bs.Year - 1 : bs.Year, previous.Year);
            }
        }
    }

    [Fact]
    public void BoundsAndInvalidDaysFailRatherThanAdjusting()
    {
        Assert.Equal(new BikramDate(1901, 1, 1), BikramSambatCalendar.MinBikram);
        Assert.Equal(new BikramDate(2199, 12, 30), BikramSambatCalendar.MaxBikram);
        Assert.Throws<ArgumentOutOfRangeException>(() => BikramSambatCalendar.FromGregorian(BikramSambatCalendar.MinGregorian.AddDays(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => BikramSambatCalendar.FromGregorian(BikramSambatCalendar.MaxGregorian.AddDays(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => BikramSambatCalendar.ToGregorian(new(2080, 6, 31)));
        Assert.Throws<ArgumentOutOfRangeException>(() => BikramSambatCalendar.DaysInMonth(2080, 13));
        Assert.Equal("2082-01-01", new BikramDate(2082, 1, 1).ToString());
    }

    [Theory]
    [InlineData(1900, 12, 30)]
    [InlineData(2200, 1, 1)]
    [InlineData(2083, 0, 1)]
    [InlineData(2083, 13, 1)]
    [InlineData(2083, 1, 0)]
    [InlineData(2083, 1, 33)]
    public void InvalidBikramComponentsAreRejected(int year, int month, int day) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BikramSambatCalendar.ToGregorian(new(year, month, day)));

    [Theory]
    [InlineData(9, 17, 3, 15, 11, 15, 0)]
    [InlineData(22, 6, 16, 15, 0, 15, 1)]
    public void NepalShiftProducesUtcEndpoints(int startHour, int endHour, int utcStartHour, int utcStartMinute, int utcEndHour, int utcEndMinute, int endDayOffset)
    {
        var date = new DateOnly(2026, 11, 28);
        var result = ShiftWindow.ForDate(date, new(startHour, 0), new(endHour, 0), "Asia/Kathmandu");
        Assert.Equal(new DateTime(2026, 11, 28, utcStartHour, utcStartMinute, 0, DateTimeKind.Utc), result.StartUtc);
        Assert.Equal(new DateTime(2026, 11, 28, utcEndHour, utcEndMinute, 0, DateTimeKind.Utc).AddDays(endDayOffset), result.EndUtc);
        Assert.Equal(DateTimeKind.Utc, result.StartUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, result.EndUtc.Kind);
    }

    [Fact]
    public void ShiftRejectsZeroLengthAndDstEndpointGapsOrAmbiguity()
    {
        Assert.Throws<ArgumentException>(() => ShiftWindow.ForDate(new(2026, 1, 1), new(9, 0), new(9, 0), "Asia/Kathmandu"));
        Assert.Throws<ArgumentException>(() => ShiftWindow.ForDate(new(2026, 3, 8), new(2, 30), new(8, 0), "America/New_York"));
        Assert.Throws<ArgumentException>(() => ShiftWindow.ForDate(new(2026, 11, 1), new(1, 30), new(8, 0), "America/New_York"));
        Assert.Throws<ArgumentException>(() => ShiftWindow.ForDate(new(2026, 3, 8), new(0, 0), new(2, 30), "America/New_York"));
        Assert.Throws<ArgumentException>(() => ShiftWindow.ForDate(new(2026, 11, 1), new(0, 0), new(1, 30), "America/New_York"));
    }

    [Theory]
    [InlineData(3, 7, 7)]
    [InlineData(10, 31, 9)]
    public void OvernightShiftAcrossDstUsesRealElapsedTime(int month, int day, int elapsedHours)
    {
        var result = ShiftWindow.ForDate(new(2026, month, day), new(23, 0), new(7, 0), "America/New_York");
        Assert.Equal(TimeSpan.FromHours(elapsedHours), result.EndUtc - result.StartUtc);
    }

    [Fact]
    public void SpecialWorkingDayOverridesEvenConflictingHolidays()
    {
        var result = CalendarDayRule.Resolve(false, true, [Holiday(true), Holiday(false)]);
        Assert.Equal(CalendarDayKind.WorkingDay, result.Kind);
        Assert.Null(result.IsPaid);
        Assert.Empty(result.HolidayIds);
    }

    [Fact]
    public void HolidayOverridesWorkweekButUnselectedOptionalDoesNot()
    {
        var mandatory = Holiday(false);
        var optional = Holiday(true) with { IsOptional = true, IsSelected = false };
        var result = CalendarDayRule.Resolve(true, false, [mandatory, optional]);
        Assert.Equal(CalendarDayKind.Holiday, result.Kind);
        Assert.Equal(false, result.IsPaid);
        Assert.Equal([mandatory.Id], result.HolidayIds);
        Assert.Equal(CalendarDayKind.WeeklyOff, CalendarDayRule.Resolve(false, false, [optional]).Kind);
        Assert.Equal(CalendarDayKind.Holiday, CalendarDayRule.Resolve(false, false, [optional with { IsSelected = true }]).Kind);
        Assert.Equal(CalendarDayKind.WorkingDay, CalendarDayRule.Resolve(true, false, []).Kind);
    }

    [Fact]
    public void ConflictingApplicablePaidStatusRequiresResolution() =>
        Assert.Throws<CalendarConflictException>(() => CalendarDayRule.Resolve(false, false, [Holiday(true), Holiday(false)]));

    [Fact]
    public void SamePaidStatusCombinesDistinctHolidaysIncludingSelectedOptional()
    {
        var mandatory = Holiday(true);
        var optional = Holiday(true) with { IsOptional = true, IsSelected = true };
        var result = CalendarDayRule.Resolve(true, false, [mandatory, optional, mandatory]);
        Assert.Equal(CalendarDayKind.Holiday, result.Kind);
        Assert.True(result.IsPaid);
        Assert.Equal(new[] { mandatory.Id, optional.Id }.Order(), result.HolidayIds);
    }

    private static ApplicableHoliday Holiday(bool paid) => new(Guid.NewGuid(), "Configured holiday", paid, false, false);
}
