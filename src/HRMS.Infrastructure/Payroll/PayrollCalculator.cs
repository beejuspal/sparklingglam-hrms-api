namespace HRMS.Infrastructure.Payroll;

/// <summary>One annual income band. UpperLimit is cumulative annual taxable income; null means no upper limit.</summary>
public sealed record TaxSlab(decimal? UpperLimit, decimal Rate);
public sealed record PayComponent(string Name, decimal Amount);
public sealed record PayrollSettings(decimal SsfEmployeeRate, decimal SsfEmployerRate, bool SsfExemptsFirstSlab, decimal? RetirementDeductionCap);
public sealed record PayrollInput(decimal MonthDays, decimal PaidDays, decimal BasicMonthly, IReadOnlyList<PayComponent> Allowances,
    IReadOnlyList<PayComponent> Deductions, bool SsfEnrolled, decimal CitMonthly, decimal? FestivalAllowance,
    IReadOnlyList<TaxSlab> Slabs, PayrollSettings Settings);
/// <summary>Kind is Earning, Deduction or Employer (employer contributions are shown but not paid out or deducted).</summary>
public sealed record PayLine(string Kind, string Name, decimal Amount);
public sealed record PayrollResult(decimal EarnedBasic, decimal Allowances, decimal Festival, decimal Gross, decimal SsfEmployee,
    decimal SsfEmployer, decimal Cit, decimal Tds, decimal OtherDeductions, decimal TotalDeductions, decimal Net, PayLine[] Lines, string[] Warnings);

/// <summary>
/// Pure monthly payroll arithmetic. Basic and allowances are prorated by paid days over BS month days; fixed deductions, CIT
/// and the festival allowance are not. SSF is a share of earned basic. TDS projects this month's regular taxable income over
/// twelve months, withholds one twelfth of that tax, and withholds the full marginal tax on a festival allowance in the month paid.
/// Every money value is rounded to 2 decimals, half away from zero.
/// </summary>
public static class PayrollCalculator
{
    public static decimal Money(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    public static PayrollResult Calculate(PayrollInput input)
    {
        if (input.MonthDays <= 0 || input.PaidDays < 0 || input.PaidDays > input.MonthDays || input.BasicMonthly < 0 || input.CitMonthly < 0 ||
            input.FestivalAllowance < 0 || input.Allowances.Any(item => item.Amount < 0) || input.Deductions.Any(item => item.Amount < 0))
            throw new ArgumentException("Payroll inputs must be non-negative and paid days must be within the month.");
        ValidateSlabs(input.Slabs);
        var warnings = new List<string>();
        var factor = input.PaidDays / input.MonthDays;
        var lines = new List<PayLine>();
        var earnedBasic = Money(input.BasicMonthly * factor);
        lines.Add(new("Earning", "Basic salary", earnedBasic));
        var allowances = 0m;
        foreach (var item in input.Allowances)
        {
            var amount = Money(item.Amount * factor);
            allowances += amount;
            lines.Add(new("Earning", item.Name, amount));
        }
        var festival = Money(input.FestivalAllowance ?? 0m);
        if (festival > 0) lines.Add(new("Earning", "Festival allowance", festival));
        var gross = earnedBasic + allowances + festival;

        var ssfEmployee = input.SsfEnrolled ? Money(earnedBasic * input.Settings.SsfEmployeeRate) : 0m;
        var ssfEmployer = input.SsfEnrolled ? Money(earnedBasic * input.Settings.SsfEmployerRate) : 0m;
        var cit = Money(input.CitMonthly);
        if (ssfEmployee > 0) lines.Add(new("Deduction", "SSF employee contribution", ssfEmployee));
        if (cit > 0) lines.Add(new("Deduction", "Citizen Investment Trust (CIT)", cit));

        var tds = 0m;
        // No slabs configured means TDS is 0; the payroll run shows that once as a run-level note.
        if (input.Slabs.Count > 0)
        {
            var retirement = (ssfEmployee + cit) * 12m;
            if (input.Settings.RetirementDeductionCap is { } cap) retirement = Math.Min(retirement, cap);
            var regularAnnual = Math.Max(0m, (earnedBasic + allowances) * 12m - retirement);
            var skipFirst = input.SsfEnrolled && input.Settings.SsfExemptsFirstSlab;
            var regularTax = AnnualTax(regularAnnual, input.Slabs, skipFirst);
            var festivalTax = festival > 0 ? AnnualTax(regularAnnual + festival, input.Slabs, skipFirst) - regularTax : 0m;
            tds = Money(regularTax / 12m + festivalTax);
        }
        if (tds > 0) lines.Add(new("Deduction", "Income tax (TDS)", tds));

        var other = 0m;
        foreach (var item in input.Deductions)
        {
            var amount = Money(item.Amount);
            other += amount;
            lines.Add(new("Deduction", item.Name, amount));
        }
        if (ssfEmployer > 0) lines.Add(new("Employer", "SSF employer contribution", ssfEmployer));
        var totalDeductions = ssfEmployee + cit + tds + other;
        var net = gross - totalDeductions;
        if (net < 0) warnings.Add("Deductions exceed earnings for this month; net pay is negative.");
        return new(earnedBasic, allowances, festival, gross, ssfEmployee, ssfEmployer, cit, tds, other, totalDeductions, net, lines.ToArray(), warnings.ToArray());
    }

    /// <summary>Progressive tax on annual income. When skipFirstSlab is set the first band is taxed at 0 (SSF contributors).</summary>
    public static decimal AnnualTax(decimal income, IReadOnlyList<TaxSlab> slabs, bool skipFirstSlab = false)
    {
        ValidateSlabs(slabs);
        var tax = 0m; var lower = 0m;
        for (var index = 0; index < slabs.Count && income > lower; index++)
        {
            var upper = slabs[index].UpperLimit ?? decimal.MaxValue;
            var portion = Math.Min(income, upper) - lower;
            if (portion > 0 && !(skipFirstSlab && index == 0)) tax += portion * slabs[index].Rate;
            lower = upper;
        }
        return tax;
    }

    public static void ValidateSlabs(IReadOnlyList<TaxSlab> slabs)
    {
        decimal previous = 0;
        for (var index = 0; index < slabs.Count; index++)
        {
            var slab = slabs[index];
            if (slab.Rate is < 0 or > 1) throw new ArgumentException("Tax rates must be between 0 and 1.");
            if (slab.UpperLimit is null && index != slabs.Count - 1) throw new ArgumentException("Only the last tax slab may be open-ended.");
            if (slab.UpperLimit is { } upper && upper <= previous) throw new ArgumentException("Tax slab limits must increase.");
            previous = slab.UpperLimit ?? previous;
        }
    }
}

/// <summary>
/// Calendar facts for one day of a payroll month. HasAttendance means a completed attendance (checked out, or still open today).
/// CheckOutMissing marks a past day whose attendance was never closed. Leave units are approved paid and unpaid leave.
/// </summary>
public sealed record PayDay(DateOnly Date, string CalendarKind, bool? HolidayIsPaid, bool InEmployment, bool HasAttendance, decimal ApprovedLeaveUnits, bool IsFuture,
    bool CheckOutMissing = false, decimal UnpaidLeaveUnits = 0);
/// <summary>AbsentDays includes NoCheckOutDays. UnpaidLeaveDays are reported separately from absence.</summary>
public sealed record PaidDaysResult(decimal PaidDays, decimal AbsentDays, int UnconfiguredDays, int FutureDays, decimal UnpaidLeaveDays = 0, decimal NoCheckOutDays = 0);

public static class PaidDays
{
    /// <summary>
    /// Weekly offs, paid holidays, attended working days and approved paid leave are paid. Approved unpaid leave is not paid.
    /// A working day without completed attendance or approved leave is unpaid absence (half a day when half-day leave covers it);
    /// a check-in that was never checked out does not count as attendance. Days outside employment and unpaid holidays are not paid.
    /// Unconfigured calendar days and future days are paid but reported so payroll can review them.
    /// </summary>
    public static PaidDaysResult Count(IEnumerable<PayDay> days)
    {
        decimal paid = 0, absent = 0, unpaidLeave = 0, noCheckOut = 0; int unconfigured = 0, future = 0;
        foreach (var day in days)
        {
            if (!day.InEmployment) continue;
            var unpaid = Math.Min(1m, day.UnpaidLeaveUnits);
            switch (day.CalendarKind)
            {
                case "WeeklyOff": paid += 1; break;
                case "Holiday": if (day.HolidayIsPaid != false) paid += 1; break;
                case "WorkingDay":
                    unpaidLeave += unpaid;
                    if (day.HasAttendance || day.IsFuture)
                    {
                        paid += 1m - unpaid;
                        if (!day.HasAttendance) future++;
                        break;
                    }
                    var covered = Math.Min(1m - unpaid, day.ApprovedLeaveUnits);
                    var missing = 1m - unpaid - covered;
                    absent += missing; paid += covered;
                    if (day.CheckOutMissing) noCheckOut += missing;
                    break;
                default: unpaidLeave += unpaid; paid += 1m - unpaid; unconfigured++; break;
            }
        }
        return new(paid, absent, unconfigured, future, unpaidLeave, noCheckOut);
    }
}
