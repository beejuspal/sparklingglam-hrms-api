using HRMS.Infrastructure.Leave;

namespace HRMS.UnitTests;

public sealed class SimpleLeaveRulesTests
{
    [Theory]
    [InlineData("Full", "WorkingDay", 1)]
    [InlineData("AM", "WorkingDay", 0.5)]
    [InlineData("PM", "WorkingDay", 0.5)]
    [InlineData("Full", "Holiday", 0)]
    [InlineData("AM", "WeeklyOff", 0)]
    public void WorkingCountUsesExplicitCalendarWhileRequestedDatesRemainIndependent(string part, string kind, decimal expected)
    {
        Assert.Equal(expected, SimpleLeaveRules.WorkingUnits(part, kind));
        Assert.True(SimpleLeaveRules.RequestedUnits(part) > 0);
    }
    [Theory]
    [InlineData("Unconfigured")]
    [InlineData("Conflict")]
    public void UnknownCalendarDoesNotGuessWorkingDays(string kind)
    {
        Assert.Null(SimpleLeaveRules.WorkingUnits("Full", kind));
        Assert.Null(SimpleLeaveRules.WorkingTotal([1m, null, 0m]));
    }
    [Fact]
    public void AllHolidayRangeStillHasRequestedDaysWithZeroWorkingCount()
    {
        Assert.Equal(2m, SimpleLeaveRules.RequestedUnits("Full") * 2);
        Assert.Equal(0m, SimpleLeaveRules.WorkingTotal([SimpleLeaveRules.WorkingUnits("Full", "Holiday"), SimpleLeaveRules.WorkingUnits("Full", "WeeklyOff")]));
    }
    [Fact]
    public void InvalidPartAndMultiDateHalfDayAreRejected()
    {
        var date = new DateOnly(2026, 11, 29);
        Assert.Throws<ArgumentException>(() => SimpleLeaveRules.ValidateRange(date, date, "Other"));
        Assert.Throws<ArgumentException>(() => SimpleLeaveRules.ValidateRange(date, date.AddDays(1), "AM"));
        Assert.Throws<ArgumentException>(() => SimpleLeaveRules.WorkingUnits("Other", "Holiday"));
        SimpleLeaveRules.ValidateRange(date, date, "PM");
    }
    [Fact]
    public void RangeBoundsDoNotAllowUnboundedCalendarWork()
    {
        var date = new DateOnly(2026, 11, 29);
        SimpleLeaveRules.ValidateRange(date, date.AddDays(365), "Full");
        Assert.Throws<ArgumentException>(() => SimpleLeaveRules.ValidateRange(date, date.AddDays(366), "Full"));
        Assert.Throws<ArgumentException>(() => SimpleLeaveRules.ValidateRange(date, date.AddDays(-1), "Full"));
    }
}
