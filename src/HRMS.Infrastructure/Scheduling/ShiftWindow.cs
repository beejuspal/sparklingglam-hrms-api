namespace HRMS.Infrastructure.Scheduling;

public sealed record ShiftWindow(DateTime StartUtc, DateTime EndUtc)
{
    public static ShiftWindow ForDate(DateOnly date, TimeOnly start, TimeOnly end, string timeZoneId)
    {
        if (start == end) throw new ArgumentException("Shift start and end times must differ.", nameof(end));
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var localStart = date.ToDateTime(start, DateTimeKind.Unspecified);
        var localEnd = (end < start ? date.AddDays(1) : date).ToDateTime(end, DateTimeKind.Unspecified);
        ValidateLocalTime(localStart, zone);
        ValidateLocalTime(localEnd, zone);
        return new(TimeZoneInfo.ConvertTimeToUtc(localStart, zone), TimeZoneInfo.ConvertTimeToUtc(localEnd, zone));
    }

    private static void ValidateLocalTime(DateTime value, TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(value) || zone.IsAmbiguousTime(value))
            throw new ArgumentException("A shift endpoint falls in an ambiguous or nonexistent local time.");
    }
}
