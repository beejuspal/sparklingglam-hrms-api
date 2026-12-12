using HRMS.Infrastructure.Attendance;
using HRMS.Infrastructure.Payroll;

namespace HRMS.UnitTests;

public sealed class MonthSummaryTests
{
    private static readonly DateOnly Today = new(2026, 12, 12);
    private static PayDay Day(int offset, string kind = "WorkingDay", bool attended = false, decimal paid = 0, decimal unpaid = 0, bool employed = true) =>
        new(Today.AddDays(offset), kind, null, employed, attended, paid, offset > 0, false, unpaid);

    [Fact]
    public void CountsWorkedAbsentAndCalendarDays()
    {
        var totals = MonthSummary.Count([Day(-6, attended: true), Day(-5), Day(-4, paid: 0.5m, attended: true), Day(-3, unpaid: 1),
            Day(-2, "WeeklyOff"), Day(-1, "Holiday", attended: true), Day(0), Day(1), Day(2, "WeeklyOff"), Day(-7, employed: false), Day(-8, "Unconfigured")], Today);
        Assert.Equal(new MonthTotals(2.5m, 1, 2, 1, 1), totals);
    }
}
