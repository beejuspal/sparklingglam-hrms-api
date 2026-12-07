using HRMS.Infrastructure.Leave;
using HRMS.Infrastructure.Payroll;

namespace HRMS.UnitTests;

public sealed class PayrollCalculatorTests
{
    private static readonly PayrollSettings Ssf = new(0.11m, 0.20m, SsfExemptsFirstSlab: true, RetirementDeductionCap: null);
    // Illustrative bands for arithmetic only; not real tax law.
    private static readonly TaxSlab[] Slabs = [new(500_000m, 0.01m), new(700_000m, 0.10m), new(null, 0.20m)];

    private static PayrollInput Input(decimal paidDays = 30, bool ssf = false, decimal? festival = null, TaxSlab[]? slabs = null,
        decimal basic = 30_000m, decimal cit = 0m, PayComponent[]? allowances = null, PayComponent[]? deductions = null) =>
        new(30, paidDays, basic, allowances ?? [], deductions ?? [], ssf, cit, festival, slabs ?? [], Ssf);

    [Fact]
    public void FullMonthWithoutSsfOrSlabsPaysBasicAndAllowances()
    {
        var result = PayrollCalculator.Calculate(Input(allowances: [new("Transport", 2_000m)]));
        Assert.Equal(30_000m, result.EarnedBasic);
        Assert.Equal(2_000m, result.Allowances);
        Assert.Equal(32_000m, result.Gross);
        Assert.Equal(0m, result.SsfEmployee);
        Assert.Equal(0m, result.Tds);
        Assert.Equal(32_000m, result.Net);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ProrationAppliesToBasicAndAllowancesButNotFixedDeductions()
    {
        var result = PayrollCalculator.Calculate(Input(paidDays: 20, allowances: [new("Transport", 3_000m)], deductions: [new("Advance", 1_000m)]));
        Assert.Equal(20_000m, result.EarnedBasic);
        Assert.Equal(2_000m, result.Allowances);
        Assert.Equal(1_000m, result.OtherDeductions);
        Assert.Equal(21_000m, result.Net);
    }

    [Fact]
    public void ProrationRoundsHalfAwayFromZeroToTwoDecimals()
    {
        // 10_000 * 29.5 / 31 = 9516.129... -> 9516.13
        var result = PayrollCalculator.Calculate(new(31, 29.5m, 10_000m, [], [], false, 0, null, [], Ssf));
        Assert.Equal(9_516.13m, result.EarnedBasic);
        Assert.Equal(0.13m, PayrollCalculator.Money(0.125m));
        Assert.Equal(-0.13m, PayrollCalculator.Money(-0.125m));
    }

    [Fact]
    public void SsfEnrolledDeductsElevenPercentAndShowsTwentyPercentEmployerShare()
    {
        var result = PayrollCalculator.Calculate(Input(ssf: true));
        Assert.Equal(3_300m, result.SsfEmployee);
        Assert.Equal(6_000m, result.SsfEmployer);
        Assert.Equal(26_700m, result.Net);
        Assert.Contains(result.Lines, line => line.Kind == "Employer" && line.Amount == 6_000m);
    }

    [Fact]
    public void SsfIsAShareOfEarnedNotFullBasic()
    {
        var result = PayrollCalculator.Calculate(Input(paidDays: 15, ssf: true));
        Assert.Equal(1_650m, result.SsfEmployee);
        Assert.Equal(3_000m, result.SsfEmployer);
    }

    [Fact]
    public void SsfOffMeansNoContributions()
    {
        var result = PayrollCalculator.Calculate(Input(ssf: false));
        Assert.Equal(0m, result.SsfEmployee);
        Assert.Equal(0m, result.SsfEmployer);
        Assert.DoesNotContain(result.Lines, line => line.Name.StartsWith("SSF", StringComparison.Ordinal));
    }

    [Fact]
    public void FestivalAllowanceIsAddedOnlyWhenIncludedAndIsNotProrated()
    {
        var without = PayrollCalculator.Calculate(Input(paidDays: 15));
        var with = PayrollCalculator.Calculate(Input(paidDays: 15, festival: 30_000m));
        Assert.Equal(0m, without.Festival);
        Assert.Equal(30_000m, with.Festival);
        Assert.Equal(without.Gross + 30_000m, with.Gross);
        Assert.Contains(with.Lines, line => line.Name == "Festival allowance");
    }

    [Fact]
    public void NoSlabsMeansZeroTds()
    {
        var result = PayrollCalculator.Calculate(Input(basic: 200_000m));
        Assert.Equal(0m, result.Tds);
    }

    [Fact]
    public void ProgressiveSlabsTaxEachBandAtItsRate()
    {
        // 600,000: 500,000 * 1% + 100,000 * 10% = 15,000
        Assert.Equal(15_000m, PayrollCalculator.AnnualTax(600_000m, Slabs));
        // 1,000,000: 5,000 + 20,000 + 300,000 * 20% = 85,000
        Assert.Equal(85_000m, PayrollCalculator.AnnualTax(1_000_000m, Slabs));
        Assert.Equal(0m, PayrollCalculator.AnnualTax(0m, Slabs));
    }

    [Fact]
    public void MonthlyTdsIsOneTwelfthOfProjectedAnnualTax()
    {
        // 50,000 * 12 = 600,000 -> 15,000 / 12 = 1,250
        var result = PayrollCalculator.Calculate(Input(basic: 50_000m, slabs: Slabs));
        Assert.Equal(1_250m, result.Tds);
        Assert.Equal(48_750m, result.Net);
    }

    [Fact]
    public void SsfContributorSkipsFirstSlabAndDeductsContributionFromTaxableIncome()
    {
        // Taxable = (50,000 - 5,500) * 12 = 534,000; first band waived; 34,000 * 10% = 3,400 / 12 = 283.33
        var result = PayrollCalculator.Calculate(Input(basic: 50_000m, ssf: true, slabs: Slabs));
        Assert.Equal(5_500m, result.SsfEmployee);
        Assert.Equal(283.33m, result.Tds);
    }

    [Fact]
    public void FestivalMarginalTaxIsWithheldInTheMonthPaid()
    {
        // Regular annual 600,000 -> 15,000. With festival 50,000 -> 650,000 -> 20,000. TDS = 1,250 + 5,000
        var result = PayrollCalculator.Calculate(Input(basic: 50_000m, festival: 50_000m, slabs: Slabs));
        Assert.Equal(6_250m, result.Tds);
    }

    [Fact]
    public void RetirementDeductionCapLimitsTheTaxableReduction()
    {
        var capped = new PayrollSettings(0.11m, 0.20m, false, 12_000m);
        // CIT 5,000/month = 60,000/year, capped at 12,000 -> taxable 588,000 -> 5,000 + 8,800 = 13,800 / 12 = 1,150
        var result = PayrollCalculator.Calculate(new(30, 30, 50_000m, [], [], false, 5_000m, null, Slabs, capped));
        Assert.Equal(5_000m, result.Cit);
        Assert.Equal(1_150m, result.Tds);
    }

    [Fact]
    public void InvalidInputsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => PayrollCalculator.Calculate(Input(paidDays: 31)));
        Assert.Throws<ArgumentException>(() => PayrollCalculator.Calculate(Input(basic: -1)));
        Assert.Throws<ArgumentException>(() => PayrollCalculator.ValidateSlabs([new(null, 0.1m), new(100m, 0.2m)]));
        Assert.Throws<ArgumentException>(() => PayrollCalculator.ValidateSlabs([new(100m, 0.1m), new(50m, 0.2m)]));
        Assert.Throws<ArgumentException>(() => PayrollCalculator.ValidateSlabs([new(100m, 1.5m)]));
    }

    [Fact]
    public void NegativeNetIsFlagged()
    {
        var result = PayrollCalculator.Calculate(Input(paidDays: 0, deductions: [new("Loan", 500m)]));
        Assert.Equal(-500m, result.Net);
        Assert.NotEmpty(result.Warnings);
    }
}

public sealed class PaidDaysTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);
    private static PayDay Working(bool attended = false, decimal leave = 0, bool future = false, bool employed = true, bool noCheckOut = false, decimal unpaid = 0) =>
        new(Day, "WorkingDay", null, employed, attended, leave, future, noCheckOut, unpaid);

    [Fact]
    public void OwnerExample_23Attended_2Leave_1Absent_1NoCheckOut_4WeeklyOffs()
    {
        // 31-day month: 27 working days and 4 weekly offs.
        var days = Enumerable.Repeat(Working(attended: true), 23)
            .Concat(Enumerable.Repeat(Working(leave: 1), 2))
            .Append(Working())
            .Append(Working(noCheckOut: true))
            .Concat(Enumerable.Repeat(new PayDay(Day, "WeeklyOff", null, true, false, 0, false), 4));
        var result = PaidDays.Count(days);
        Assert.Equal(29m, result.PaidDays);
        Assert.Equal(2m, result.AbsentDays);
        Assert.Equal(1m, result.NoCheckOutDays);
        var pay = PayrollCalculator.Calculate(new(31, result.PaidDays, 31_000, [], [], false, 0, null, [], new(0.11m, 0.20m, true, null)));
        Assert.Equal(29_000m, pay.EarnedBasic); // 31,000 / 31 = 1,000 per day; 2 unpaid days
    }

    [Fact]
    public void UnpaidLeaveIsNotPaidAndIsReportedApartFromAbsence()
    {
        var result = PaidDays.Count([Working(unpaid: 1), Working(unpaid: 0.5m), Working(unpaid: 0.5m, attended: true), Working(unpaid: 0.5m, leave: 0.5m), Working(unpaid: 1, future: true)]);
        Assert.Equal(1m, result.PaidDays);              // 0 + 0 + 0.5 + 0.5 + 0 (approved unpaid leave on a future day is still unpaid)
        Assert.Equal(3.5m, result.UnpaidLeaveDays);
        Assert.Equal(0.5m, result.AbsentDays);          // second day: half unpaid leave, half not covered
    }

    [Fact]
    public void LeaveOrAttendanceCoversADayWithoutCheckOut()
    {
        var result = PaidDays.Count([Working(noCheckOut: true, leave: 1), Working(noCheckOut: true, leave: 0.5m)]);
        Assert.Equal(1.5m, result.PaidDays);
        Assert.Equal(0.5m, result.NoCheckOutDays);
    }

    [Fact]
    public void AttendedLeaveWeeklyOffAndPaidHolidaysArePaid()
    {
        var result = PaidDays.Count([Working(attended: true), Working(leave: 1), new(Day, "WeeklyOff", null, true, false, 0, false), new(Day, "Holiday", true, true, false, 0, false)]);
        Assert.Equal(4m, result.PaidDays);
        Assert.Equal(0m, result.AbsentDays);
    }

    [Fact]
    public void UnattendedWorkingDayWithoutLeaveIsUnpaidAndHalfDayLeaveCoversHalf()
    {
        var result = PaidDays.Count([Working(), Working(leave: 0.5m)]);
        Assert.Equal(0.5m, result.PaidDays);
        Assert.Equal(1.5m, result.AbsentDays);
    }

    [Fact]
    public void DaysOutsideEmploymentAndUnpaidHolidaysAreNotPaid()
    {
        var result = PaidDays.Count([Working(employed: false), new(Day, "Holiday", false, true, false, 0, false)]);
        Assert.Equal(0m, result.PaidDays);
        Assert.Equal(0m, result.AbsentDays);
    }

    [Fact]
    public void FutureAndUnconfiguredDaysArePaidButCounted()
    {
        var result = PaidDays.Count([Working(future: true), new(Day, "Unconfigured", null, true, false, 0, false)]);
        Assert.Equal(2m, result.PaidDays);
        Assert.Equal(1, result.FutureDays);
        Assert.Equal(1, result.UnconfiguredDays);
    }
}

public sealed class LeaveBalanceTests
{
    [Theory]
    [InlineData(12, 10, 0, 2, false)]
    [InlineData(12, 10, 1, 2, true)]
    [InlineData(12, 0, 0, 12.5, true)]
    [InlineData(0, 0, 0, 0.5, true)]
    public void RequestExceedsWhenApprovedPendingAndRequestedPassEntitlement(decimal entitlement, decimal approved, decimal pending, decimal requested, bool exceeds) =>
        Assert.Equal(exceeds, SimpleLeaveRules.ExceedsBalance(entitlement, approved, pending, requested));

    [Fact]
    public void FiscalYearStartsOnFirstShrawan()
    {
        var (from, to) = NepalFiscalYear.Range(2083);
        Assert.Equal(2083, NepalFiscalYear.Of(from));
        Assert.Equal(2083, NepalFiscalYear.Of(to));
        Assert.Equal(2082, NepalFiscalYear.Of(from.AddDays(-1)));
        Assert.Equal(2084, NepalFiscalYear.Of(to.AddDays(1)));
        Assert.Equal("2083/84", NepalFiscalYear.Label(2083));
        Assert.Equal(2082, NepalFiscalYear.OfMonth(2083, 3));
        Assert.Equal(2083, NepalFiscalYear.OfMonth(2083, 4));
    }

    [Fact]
    public void BsMonthRangeCoversEveryDayOfTheMonth()
    {
        var (from, to) = NepalFiscalYear.Month(2083, 8);
        var days = to.DayNumber - from.DayNumber + 1;
        Assert.InRange(days, 29, 32);
        Assert.Equal(8, HRMS.Infrastructure.Scheduling.BikramSambatCalendar.FromGregorian(from).Month);
        Assert.Equal(1, HRMS.Infrastructure.Scheduling.BikramSambatCalendar.FromGregorian(from).Day);
        Assert.Equal(9, HRMS.Infrastructure.Scheduling.BikramSambatCalendar.FromGregorian(to.AddDays(1)).Month);
    }
}
