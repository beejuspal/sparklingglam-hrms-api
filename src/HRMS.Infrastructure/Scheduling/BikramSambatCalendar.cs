using System.Globalization;
using NepDate;

namespace HRMS.Infrastructure.Scheduling;

public readonly record struct BikramDate(int Year, int Month, int Day)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Year:D4}-{Month:D2}-{Day:D2}");
}

/// <summary>Strict date-only adapter over the pinned NepDate calendar data; no holiday or fiscal policy.</summary>
public static class BikramSambatCalendar
{
    public static BikramDate MinBikram { get; } = Convert(NepaliDate.MinValue);
    public static BikramDate MaxBikram { get; } = Convert(NepaliDate.MaxValue);
    public static DateOnly MinGregorian { get; } = DateOnly.FromDateTime(NepaliDate.MinValue.EnglishDate);
    public static DateOnly MaxGregorian { get; } = DateOnly.FromDateTime(NepaliDate.MaxValue.EnglishDate);

    public static DateOnly ToGregorian(BikramDate date) =>
        DateOnly.FromDateTime(new NepaliDate(date.Year, date.Month, date.Day).EnglishDate);

    public static BikramDate FromGregorian(DateOnly date)
    {
        if (date < MinGregorian || date > MaxGregorian)
            throw new ArgumentOutOfRangeException(nameof(date), "The date is outside the supported Bikram Sambat calendar range.");
        return Convert(new NepaliDate(date.ToDateTime(TimeOnly.MinValue)));
    }

    public static int DaysInMonth(int year, int month) => new NepaliDate(year, month, 1).MonthEndDay;

    private static BikramDate Convert(NepaliDate date) => new(date.Year, date.Month, date.Day);
}
