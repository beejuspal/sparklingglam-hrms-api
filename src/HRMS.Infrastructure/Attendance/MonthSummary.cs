using HRMS.Infrastructure.Payroll;

namespace HRMS.Infrastructure.Attendance;

/// <summary>One employee's totals for a BS month. Leave values count working days only.</summary>
public sealed record MonthTotals(decimal DaysWorked, decimal AbsentDays, int WeeklyOffs, int Holidays, int NoShiftDays);

public static class MonthSummary
{
    /// <summary>
    /// Days outside employment are ignored. Weekly offs, holidays and days without a shift are counted for the whole month.
    /// A day with completed attendance counts as worked, less any approved leave on a working day. A past working day without
    /// completed attendance is absent except for its approved leave. Today without attendance and future days are not judged yet.
    /// PayDay.IsFuture marks dates after today.
    /// </summary>
    public static MonthTotals Count(IEnumerable<PayDay> days, DateOnly today)
    {
        decimal worked = 0, absent = 0; int offs = 0, holidays = 0, noShift = 0;
        foreach (var day in days)
        {
            if (!day.InEmployment) continue;
            var working = day.CalendarKind == "WorkingDay";
            if (day.CalendarKind == "WeeklyOff") offs++;
            else if (day.CalendarKind == "Holiday") holidays++;
            else if (!working) noShift++;
            var leave = working ? Math.Min(1m, day.ApprovedLeaveUnits + day.UnpaidLeaveUnits) : 0m;
            if (day.HasAttendance) worked += 1m - leave;
            else if (working && day.Date < today) absent += 1m - leave;
        }
        return new(worked, absent, offs, holidays, noShift);
    }
}
