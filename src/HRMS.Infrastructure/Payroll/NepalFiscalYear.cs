using HRMS.Infrastructure.Scheduling;

namespace HRMS.Infrastructure.Payroll;

/// <summary>Nepal's fiscal year runs from 1 Shrawan (BS month 4) to the last day of Ashadh. It is named by its starting BS year.</summary>
public static class NepalFiscalYear
{
    public static int Of(DateOnly date)
    {
        var bs = BikramSambatCalendar.FromGregorian(date);
        return bs.Month >= 4 ? bs.Year : bs.Year - 1;
    }
    public static int OfMonth(int bsYear, int bsMonth) => bsMonth >= 4 ? bsYear : bsYear - 1;
    public static (DateOnly From, DateOnly To) Range(int fiscalYear) =>
        (BikramSambatCalendar.ToGregorian(new(fiscalYear, 4, 1)), BikramSambatCalendar.ToGregorian(new(fiscalYear + 1, 4, 1)).AddDays(-1));
    public static (DateOnly From, DateOnly To) Month(int bsYear, int bsMonth)
    {
        if (bsMonth is < 1 or > 12) throw new ArgumentOutOfRangeException(nameof(bsMonth));
        return (BikramSambatCalendar.ToGregorian(new(bsYear, bsMonth, 1)),
            BikramSambatCalendar.ToGregorian(new(bsYear, bsMonth, BikramSambatCalendar.DaysInMonth(bsYear, bsMonth))));
    }
    /// <summary>A payroll draft may be created up to the current BS month, never for a later one.</summary>
    public static bool IsFutureMonth(int bsYear, int bsMonth, DateOnly today) => Month(bsYear, bsMonth).From > today;
    /// <summary>A payroll run may be submitted and approved only after its last day (today in the organization's time zone).</summary>
    public static bool HasEnded(int bsYear, int bsMonth, DateOnly today) => Month(bsYear, bsMonth).To < today;
    public static string Label(int fiscalYear) => $"{fiscalYear}/{(fiscalYear + 1) % 100:D2}";
}
