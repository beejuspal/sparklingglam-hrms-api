namespace HRMS.Infrastructure.Scheduling;

public enum CalendarDayKind { WorkingDay, Holiday, WeeklyOff }

public sealed record ApplicableHoliday(Guid Id, string Name, bool IsPaid, bool IsOptional, bool IsSelected);
public sealed record CalendarDayResult(CalendarDayKind Kind, bool? IsPaid, Guid[] HolidayIds);
public sealed class CalendarConflictException() : InvalidOperationException("Applicable holidays disagree on paid status. HR must resolve the conflict.");

public static class CalendarDayRule
{
    /// <summary>The caller scopes holidays to the organization, employee and date before resolving precedence.</summary>
    public static CalendarDayResult Resolve(bool configuredWorkday, bool specialWorkday, IEnumerable<ApplicableHoliday> holidays)
    {
        ArgumentNullException.ThrowIfNull(holidays);
        if (specialWorkday) return new(CalendarDayKind.WorkingDay, null, []);
        var applicable = holidays.Where(x => !x.IsOptional || x.IsSelected).ToArray();
        if (applicable.Select(x => x.IsPaid).Distinct().Count() > 1) throw new CalendarConflictException();
        if (applicable.Length > 0)
            return new(CalendarDayKind.Holiday, applicable[0].IsPaid, applicable.Select(x => x.Id).Distinct().Order().ToArray());
        return new(configuredWorkday ? CalendarDayKind.WorkingDay : CalendarDayKind.WeeklyOff, null, []);
    }
}
