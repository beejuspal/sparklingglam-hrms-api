using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Scheduling;

public sealed partial class SchedulingService
{
    public async Task<EmployeeCalendar> CalendarAsync(MeResponse me, Guid employee, string? fromText, string? toText, CancellationToken ct)
    {
        var from = Date(fromText); var to = Date(toText); if (to < from || (to - from).TotalDays > 365) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockReadAsync(c, tx, Org, ct); await RequireEmployeeReadAsync(c, tx, me, employee, ct);
        var result = await ResolveCalendarAsync(c, tx, employee, from, to, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>The caller authorizes the employee and holds the shared scheduling gate in this transaction.</summary>
    public async Task<EmployeeCalendar> ResolveCalendarAsync(SqlConnection c, DbTransaction tx, Guid employee, DateTime from, DateTime to, CancellationToken ct)
    {
        if (from != from.Date || to != to.Date || to < from || (to - from).TotalDays > 365) throw PeopleFailure.Invalid();
        var profile = await EmployeeAsync(c, tx, employee, ct); var zone = await ZoneAsync(c, tx, ct);
        var assignments = (await c.QueryAsync<AssignmentRow>(Cmd("SELECT Id,EmployeeId,ShiftId,EffectiveFrom,EffectiveTo,Version FROM scheduling.EmployeeShiftAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND EffectiveFrom<=@To AND (EffectiveTo IS NULL OR EffectiveTo>@From);", new { Org, Employee = employee, From = from, To = to }, tx, ct))).ToArray();
        var revisions = (await c.QueryAsync<RevisionRow>(Cmd("SELECT r.Id,r.ShiftId,s.Code,r.Name,r.EffectiveFrom,r.TimeZoneId,r.StartTime,r.EndTime,r.WorkingDaysMask,r.GraceMinutes,r.FullDayMinutes,r.HalfDayMinutes,r.OvertimeEligible,r.OptionalHolidayQuota,r.IsActive FROM scheduling.ShiftRevisions r JOIN scheduling.WorkShifts s ON s.OrganizationId=r.OrganizationId AND s.Id=r.ShiftId WHERE r.OrganizationId=@Org AND r.EffectiveFrom<=@To AND EXISTS(SELECT 1 FROM scheduling.EmployeeShiftAssignments a WHERE a.OrganizationId=r.OrganizationId AND a.ShiftId=r.ShiftId AND a.EmployeeId=@Employee);", new { Org, Employee = employee, To = to }, tx, ct))).ToArray();
        var employment = (await c.QueryAsync<EmploymentScope>(Cmd("SELECT DepartmentId,WorkLocationId,EffectiveFrom,EffectiveTo FROM people.EmployeeEmploymentHistory WHERE OrganizationId=@Org AND EmployeeId=@Employee AND EffectiveFrom<=@To AND (EffectiveTo IS NULL OR EffectiveTo>@From);", new { Org, Employee = employee, From = from, To = to }, tx, ct))).ToArray();
        var holidays = (await c.QueryAsync<HolidayRow>(Cmd($"SELECT {HolidayColumns} FROM scheduling.Holidays WHERE OrganizationId=@Org AND IsActive=1;", new { Org }, tx, ct))).ToArray();
        var specials = (await c.QueryAsync<SpecialRow>(Cmd($"SELECT {SpecialColumns} FROM scheduling.SpecialWorkingDays WHERE OrganizationId=@Org AND IsActive=1 AND (EmployeeId IS NULL OR EmployeeId=@Employee) AND [Date] BETWEEN @From AND @To;", new { Org, Employee = employee, From = from, To = to }, tx, ct))).ToArray();
        var selected = (await c.QueryAsync<SelectionRow>(Cmd("SELECT Id,HolidayId,[Date],PeriodId,Status,Version FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND EmployeeId=@Employee AND Status='Selected' AND [Date] BETWEEN @From AND @To;", new { Org, Employee = employee, From = from, To = to }, tx, ct))).ToArray();
        var days = new List<CalendarDayItem>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            ResolvedShift? schedule = null;
            try
            {
                if (date < profile.JoiningDate || (profile.LeavingDate is { } left && date > left)) { days.Add(Unconfigured(date, "Outside this employee's employment dates.")); continue; }
                var matches = assignments.Where(row => row.EffectiveFrom <= date && (row.EffectiveTo is null || row.EffectiveTo > date)).ToArray();
                if (matches.Length > 1) throw PeopleFailure.Conflict("Shift assignments overlap. HR must resolve the schedule.");
                if (matches.Length == 1)
                {
                    var revision = revisions.Where(row => row.ShiftId == matches[0].ShiftId && row.EffectiveFrom <= date).OrderByDescending(row => row.EffectiveFrom).FirstOrDefault();
                    if (revision is null || !revision.IsActive) throw PeopleFailure.Conflict("The assigned shift has no active revision for this working date.");
                    schedule = revision.Resolved();
                    _ = ShiftWindow.ForDate(DateOnly.FromDateTime(date), schedule.StartTime, schedule.EndTime, schedule.TimeZoneId);
                }
                var scopes = employment.Where(row => row.EffectiveFrom <= date && (row.EffectiveTo is null || row.EffectiveTo > date)).ToArray();
                if (scopes.Length > 1) throw PeopleFailure.Conflict("Employment assignments overlap. HR must resolve holiday applicability.");
                var applicable = holidays.Where(holiday => Applies(holiday, scopes.SingleOrDefault()) && Occurs(holiday, date)).ToArray();
                var chosen = selected.Where(row => row.Date == date).Select(row => row.HolidayId).ToHashSet();
                var special = specials.Where(row => row.Date == date).ToArray();
                if (special.Select(row => row.IsPaid).Distinct().Count() > 1) throw PeopleFailure.Conflict("Applicable special working days disagree on paid status. HR must resolve the conflict.");
                var optional = applicable.Where(row => row.Type == "Optional").OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Id).Select(row => new OptionalHolidayCandidate(row.Id, row.Name, row.IsPaid)).ToArray();
                var selectedIds = optional.Where(row => chosen.Contains(row.Id)).Select(row => row.Id).ToArray();
                if (schedule is null && special.Length == 0 && !applicable.Any(row => row.Type == "Mandatory" || chosen.Contains(row.Id))) { days.Add(Unconfigured(date, "Assign a shift to configure this employee's workweek.", optional)); continue; }
                var weekday = date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;
                var resolved = CalendarDayRule.Resolve(schedule?.WorkingDays.Contains(weekday) == true, special.Length > 0, applicable.Select(row => new ApplicableHoliday(row.Id, row.Name, row.IsPaid, row.Type == "Optional", chosen.Contains(row.Id))));
                var applied = resolved.HolidayIds.ToHashSet();
                days.Add(new(Day(date), schedule?.ShiftRevisionId, schedule?.Name, schedule?.TimeZoneId ?? zone, resolved.Kind.ToString(), special.Length > 0 ? special[0].IsPaid : resolved.IsPaid,
                    resolved.HolidayIds, applicable.Where(row => applied.Contains(row.Id)).Select(row => row.Name).ToArray(), selectedIds, schedule?.OptionalHolidayQuota ?? 0,
                    special.Length > 0 ? "Special working day: " + string.Join("; ", special.Select(row => row.Reason).Distinct()) : null, optional));
            }
            catch (Exception error) when (error is PeopleFailure or CalendarConflictException or ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                var detail = error is PeopleFailure or CalendarConflictException ? error.Message : "A calendar date or timezone endpoint is outside supported conversion rules. HR must resolve it.";
                days.Add(new(Day(date), schedule?.ShiftRevisionId, schedule?.Name, schedule?.TimeZoneId ?? zone, "Conflict", null, [], [], [], schedule?.OptionalHolidayQuota ?? 0, detail, []));
            }
        }
        return new(employee, Day(from), Day(to), days.ToArray(), new(profile.Id, profile.EmployeeCode, profile.FullName, profile.WorkEmail, profile.Status));
        CalendarDayItem Unconfigured(DateTime date, string detail, OptionalHolidayCandidate[]? optional = null) => new(Day(date), null, null, zone, "Unconfigured", null, [], [], [], 0, detail, optional ?? []);
    }

    private static bool Applies(HolidayRow holiday, EmploymentScope? scope) =>
        (!holiday.DepartmentId.HasValue || holiday.DepartmentId == scope?.DepartmentId) && (!holiday.WorkLocationId.HasValue || holiday.WorkLocationId == scope?.WorkLocationId);
    private static bool Occurs(HolidayRow holiday, DateTime date)
    {
        if (holiday.Recurrence == "None") return holiday.Date == date;
        if (holiday.Recurrence == "AnnualGregorian") return holiday.Date.Month == date.Month && holiday.Date.Day == date.Day;
        if (holiday.Recurrence == "AnnualBikramSambat")
        {
            var anchor = BikramSambatCalendar.FromGregorian(DateOnly.FromDateTime(holiday.Date)); var requested = BikramSambatCalendar.FromGregorian(DateOnly.FromDateTime(date));
            return anchor.Month == requested.Month && anchor.Day == requested.Day;
        }
        throw PeopleFailure.Conflict("The holiday recurrence rule is unsupported.");
    }
    internal sealed class EmploymentScope { public Guid DepartmentId { get; set; } public Guid WorkLocationId { get; set; } public DateTime EffectiveFrom { get; set; } public DateTime? EffectiveTo { get; set; } }
    internal sealed class SelectionRow
    {
        public Guid Id { get; set; }
        public Guid HolidayId { get; set; }
        public DateTime Date { get; set; }
        public Guid PeriodId { get; set; }
        public string Status { get; set; } = ""; public byte[] Version { get; set; } = [];
        public OptionalSelectionItem Item() => new(Id, HolidayId, Day(Date), PeriodId, Status, SchedulingService.Version(Version));
    }
}
