namespace HRMS.Infrastructure.Leave;

public static class SimpleLeaveRules
{
    public static decimal RequestedUnits(string dayPart) => dayPart switch
    {
        "Full" => 1m,
        "AM" or "PM" => 0.5m,
        _ => throw new ArgumentException("Choose Full, AM or PM.", nameof(dayPart))
    };
    public static void ValidateRange(DateOnly from, DateOnly to, string dayPart)
    {
        _ = RequestedUnits(dayPart);
        if (to < from || to.DayNumber - from.DayNumber > 365 || (dayPart != "Full" && from != to))
            throw new ArgumentException("Use an inclusive range of at most 366 days, or one date for half-day leave.");
    }
    public static decimal? WorkingUnits(string dayPart, string calendarKind)
    {
        var units = RequestedUnits(dayPart);
        return calendarKind switch
        {
            "WorkingDay" => units,
            "Holiday" or "WeeklyOff" => 0m,
            "Unconfigured" or "Conflict" => null,
            _ => throw new ArgumentException("Unknown calendar day kind.", nameof(calendarKind))
        };
    }
    /// <summary>A request exceeds the balance when approved, pending and requested working days together pass the yearly entitlement.</summary>
    public static bool ExceedsBalance(decimal entitlement, decimal approved, decimal pending, decimal requested) =>
        approved + pending + requested > entitlement;
    public static decimal? WorkingTotal(IEnumerable<decimal?> units)
    {
        var values = units.ToArray();
        return values.Any(value => !value.HasValue) ? null : values.Sum(value => value!.Value);
    }
}
