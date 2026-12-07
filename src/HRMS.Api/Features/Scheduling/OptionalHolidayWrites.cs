using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Scheduling;

namespace HRMS.Api.Features.Scheduling;

public sealed partial class SchedulingService
{
    private static Guid SelectionEmployee(MeResponse me)
    {
        if (!Can(me, "holiday.select.own")) throw new PeopleFailure("forbidden", 403, "Optional holiday selection permission is required.");
        return me.EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required.");
    }

    public async Task<OptionalSelectionItem[]> SelectionsAsync(MeResponse me, Guid period, CancellationToken ct)
    {
        var employee = SelectionEmployee(me);
        await using var c = await connections.OpenAsync(ct);
        var rows = await c.QueryAsync<SelectionRow>(Cmd("SELECT Id,HolidayId,[Date],PeriodId,Status,Version FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND EmployeeId=@Employee AND PeriodId=@Period ORDER BY [Date],Id;", new { Org, Employee = employee, Period = period }, null, ct));
        return rows.Select(row => row.Item()).ToArray();
    }

    public async Task<OptionalSelectionItem> SelectOptionalAsync(MeResponse me, OptionalSelectionInput input, CancellationToken ct)
    {
        var employee = SelectionEmployee(me); var date = Date(input.Date);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        var profile = await EmployeeAsync(c, tx, employee, ct);
        if (profile.Status != "Active" || date < profile.JoiningDate || (profile.LeavingDate is { } left && date > left)) throw PeopleFailure.Conflict("Optional holidays require active employment on the selected date.");
        if (date < await TodayAsync(c, tx, ct)) throw PeopleFailure.Conflict("Past optional holiday selections cannot be changed.");
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate=@Date;", new { Org, Employee = employee, Date = date }, tx, ct)) != 0) throw PeopleFailure.Conflict("An optional holiday cannot change after attendance has been recorded for that date.");
        var period = await PeriodAsync(c, tx, input.PeriodId, ct);
        if (period.Kind != "Leave" || date < period.FromDate || date >= period.ToDate) throw PeopleFailure.Conflict("Select an explicitly configured leave-year period containing the holiday date.");
        var holiday = await HolidayAsync(c, tx, input.HolidayId, ct);
        var scopes = (await c.QueryAsync<EmploymentScope>(Cmd("SELECT DepartmentId,WorkLocationId,EffectiveFrom,EffectiveTo FROM people.EmployeeEmploymentHistory WHERE OrganizationId=@Org AND EmployeeId=@Employee AND EffectiveFrom<=@Date AND (EffectiveTo IS NULL OR EffectiveTo>@Date);", new { Org, Employee = employee, Date = date }, tx, ct))).ToArray();
        if (scopes.Length > 1) throw PeopleFailure.Conflict("Employment assignments overlap. HR must resolve holiday applicability.");
        if (!holiday.IsActive || holiday.Type != "Optional" || !Applies(holiday, scopes.SingleOrDefault()) || !Occurs(holiday, date)) throw PeopleFailure.Conflict("The selected optional holiday does not apply to this employee and date.");
        var schedule = await ResolveScheduleAsync(c, tx, employee, date, ct);
        if (schedule is null) throw PeopleFailure.Conflict("Assign a shift with an optional holiday quota before making selections.");
        var count = await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND EmployeeId=@Employee AND PeriodId=@Period AND Status='Selected';", new { Org, Employee = employee, Period = input.PeriodId }, tx, ct));
        if (count >= schedule.OptionalHolidayQuota) throw PeopleFailure.Conflict("The optional holiday quota for this leave-year period has been reached.");
        var id = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("INSERT scheduling.OptionalHolidaySelections(Id,OrganizationId,EmployeeId,HolidayId,[Date],PeriodId,Status) VALUES(@Id,@Org,@Employee,@Holiday,@Date,@Period,'Selected');", new { Id = id, Org, Employee = employee, Holiday = input.HolidayId, Date = date, Period = input.PeriodId }, tx, ct));
        var result = (await c.QuerySingleAsync<SelectionRow>(Cmd("SELECT Id,HolidayId,[Date],PeriodId,Status,Version FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct))).Item();
        await AuditAsync(c, tx, me.Id, id, "optional-holiday.selected", null, result, ct); await tx.CommitAsync(ct); return result;
    }

    public async Task<OptionalSelectionItem> CancelOptionalAsync(MeResponse me, Guid id, OptionalSelectionCancellation input, CancellationToken ct)
    {
        var employee = SelectionEmployee(me);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        var row = await c.QuerySingleOrDefaultAsync<SelectionRow>(Cmd("SELECT Id,HolidayId,[Date],PeriodId,Status,Version FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND EmployeeId=@Employee AND Id=@Id;", new { Org, Employee = employee, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
        Check(row.Version, input.Version);
        if (row.Status != "Selected") throw PeopleFailure.Conflict("This selection is already cancelled.");
        if (row.Date < await TodayAsync(c, tx, ct)) throw PeopleFailure.Conflict("Past optional holiday selections cannot be changed.");
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND EmployeeId=@Employee AND WorkingDate=@Date;", new { Org, Employee = employee, Date = row.Date }, tx, ct)) != 0) throw PeopleFailure.Conflict("An optional holiday cannot change after attendance has been recorded for that date.");
        await c.ExecuteAsync(Cmd("UPDATE scheduling.OptionalHolidaySelections SET Status='Cancelled',UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND EmployeeId=@Employee AND Id=@Id;", new { Org, Employee = employee, Id = id, Now }, tx, ct));
        var result = (await c.QuerySingleAsync<SelectionRow>(Cmd("SELECT Id,HolidayId,[Date],PeriodId,Status,Version FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct))).Item();
        await AuditAsync(c, tx, me.Id, id, "optional-holiday.cancelled", row.Item(), result, ct); await tx.CommitAsync(ct); return result;
    }
}
