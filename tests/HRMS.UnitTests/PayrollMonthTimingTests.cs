using HRMS.Infrastructure.Payroll;

namespace HRMS.UnitTests;

/// <summary>Payroll may be drafted from the first day of a BS month and submitted or approved only after its last day.</summary>
public sealed class PayrollMonthTimingTests
{
    [Theory]
    [InlineData(2082, 12)]
    [InlineData(2083, 1)]
    [InlineData(2083, 8)]
    public void MonthBoundaries(int year, int month)
    {
        var (from, to) = NepalFiscalYear.Month(year, month);

        Assert.True(NepalFiscalYear.IsFutureMonth(year, month, from.AddDays(-1)));
        Assert.False(NepalFiscalYear.IsFutureMonth(year, month, from));
        Assert.False(NepalFiscalYear.IsFutureMonth(year, month, to.AddDays(1)));

        Assert.False(NepalFiscalYear.HasEnded(year, month, from));
        Assert.False(NepalFiscalYear.HasEnded(year, month, to));
        Assert.True(NepalFiscalYear.HasEnded(year, month, to.AddDays(1)));
    }

    [Fact]
    public void NextYearIsFutureAcrossTheYearBoundary()
    {
        var lastDayOf2082 = NepalFiscalYear.Month(2082, 12).To;
        Assert.True(NepalFiscalYear.IsFutureMonth(2083, 1, lastDayOf2082));
        Assert.True(NepalFiscalYear.HasEnded(2082, 12, lastDayOf2082.AddDays(1)));
    }
}
