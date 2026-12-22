using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Scheduling;
using HRMS.Infrastructure.Attendance;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Payroll;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Attendance;

public sealed record MonthlySummaryRow(Guid EmployeeId, string EmployeeCode, string EmployeeName, decimal DaysWorked, decimal AbsentDays,
    decimal PaidLeaveDays, decimal UnpaidLeaveDays, decimal PendingLeaveDays, int WeeklyOffs, int Holidays, int NoShiftDays);
public sealed record MonthlySummaryResponse(int BsYear, int BsMonth, string From, string To, string Today, MonthlySummaryRow[] Items);

/// <summary>Read-only month totals per employee from the work calendar, attendance and leave requests.</summary>
public sealed class MonthlySummaryService(SqlConnectionFactory connections, IOptions<AuthOptions> auth, TimeProvider clock, SchedulingService scheduling)
{
    private Guid Org => auth.Value.OrganizationId;
    private static bool Can(MeResponse me, string permission) => me.Permissions.Contains(permission, StringComparer.Ordinal);

    public async Task<MonthlySummaryResponse> GetAsync(MeResponse me, int? bsYear, int? bsMonth, CancellationToken ct)
    {
        // Everyone sees only what their attendance permissions already show: all, their direct reports, or themselves.
        var all = Can(me, "attendance.read.all");
        var team = Can(me, "attendance.read.team") && me.EmployeeId.HasValue;
        var own = Can(me, "attendance.read.own") && me.EmployeeId.HasValue;
        if (!all && !team && !own) throw new PeopleFailure("forbidden", 403, "You do not have permission to view attendance.");

        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        CommandDefinition Cmd(string sql, object args) => new(sql, args, tx, commandTimeout: 15, cancellationToken: ct);
        var zone = await c.QuerySingleAsync<string>(Cmd("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org }));
        var today = TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, TimeZoneInfo.FindSystemTimeZoneById(zone)).Date;
        var current = BikramSambatCalendar.FromGregorian(DateOnly.FromDateTime(today));
        var year = bsYear ?? current.Year; var month = bsMonth ?? current.Month;
        DateOnly first, last;
        try { (first, last) = NepalFiscalYear.Month(year, month); }
        catch (ArgumentOutOfRangeException) { throw PeopleFailure.Invalid(); }
        var from = first.ToDateTime(TimeOnly.MinValue); var to = last.ToDateTime(TimeOnly.MinValue);
        await SchedulingGate.LockReadAsync(c, tx, Org, ct);

        var employees = (await c.QueryAsync<EmployeeRow>(Cmd("""
            SELECT e.Id,e.EmployeeCode,e.FirstName+' '+e.LastName FullName,e.JoiningDate,e.LeavingDate FROM people.Employees e
            WHERE e.OrganizationId=@Org AND e.JoiningDate<=@To AND (e.LeavingDate IS NULL OR e.LeavingDate>=@From) AND (e.Status='Active' OR e.LeavingDate IS NOT NULL)
            AND (@All=1 OR (@Own=1 AND e.Id=@Self) OR (@Team=1 AND EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments m WHERE m.OrganizationId=e.OrganizationId
                AND m.EmployeeId=e.Id AND m.ManagerEmployeeId=@Self AND m.EffectiveFrom<=@Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo>@Today))))
            ORDER BY e.EmployeeCode;
            """, new { Org, From = from, To = to, Today = today, All = all, Own = own, Team = team, Self = me.EmployeeId }))).ToArray();
        var attended = (await c.QueryAsync<(Guid EmployeeId, DateTime Date, bool Complete)>(Cmd("SELECT EmployeeId,WorkingDate,CAST(CASE WHEN Completeness='Complete' THEN 1 ELSE 0 END AS bit) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND WorkingDate BETWEEN @From AND @To;", new { Org, From = from, To = to })))
            .ToDictionary(row => (row.EmployeeId, row.Date), row => row.Complete);
        var leave = (await c.QueryAsync<(Guid EmployeeId, DateTime Date, decimal Paid, decimal Unpaid, decimal Pending)>(Cmd("""
            SELECT d.EmployeeId,d.BusinessDate,
                SUM(CASE WHEN r.Status='Approved' AND COALESCE(t.IsPaid,1)=1 THEN COALESCE(d.WorkingUnits,d.RequestedUnits) ELSE 0 END),
                SUM(CASE WHEN r.Status='Approved' AND t.IsPaid=0 THEN COALESCE(d.WorkingUnits,d.RequestedUnits) ELSE 0 END),
                SUM(CASE WHEN r.Status='Pending' THEN COALESCE(d.WorkingUnits,d.RequestedUnits) ELSE 0 END)
            FROM [leave].SimpleRequestDays d JOIN [leave].SimpleRequests r ON r.OrganizationId=d.OrganizationId AND r.Id=d.RequestId
            LEFT JOIN [leave].Types t ON t.OrganizationId=r.OrganizationId AND t.Id=r.LeaveTypeId
            WHERE d.OrganizationId=@Org AND r.Status IN ('Approved','Pending') AND d.BusinessDate BETWEEN @From AND @To GROUP BY d.EmployeeId,d.BusinessDate;
            """, new { Org, From = from, To = to }))).ToDictionary(row => (row.EmployeeId, row.Date), row => (row.Paid, row.Unpaid, row.Pending));

        var goLive = await c.ExecuteScalarAsync<DateTime?>(Cmd("SELECT GoLiveDate FROM org.Organizations WHERE Id=@Org;", new { Org }));
        var rows = new List<MonthlySummaryRow>();
        foreach (var employee in employees)
        {
            Dictionary<DateTime, string> calendar;
            try
            {
                calendar = (await scheduling.ResolveCalendarAsync(c, tx, employee.Id, from, to, ct)).Days
                    .ToDictionary(day => DateTime.ParseExact(day.Date, "yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture), day => day.Kind);
            }
            catch (PeopleFailure) { calendar = []; }
            var days = new List<PayDay>(); decimal paid = 0, unpaid = 0, pending = 0;
            for (var date = from; date <= to; date = date.AddDays(1))
            {
                var employed = date >= employee.JoiningDate && (goLive is null || date >= goLive) && (employee.LeavingDate is null || date <= employee.LeavingDate);
                var record = attended.TryGetValue((employee.Id, date), out var complete) ? complete : (bool?)null;
                var units = leave.GetValueOrDefault((employee.Id, date));
                if (employed) { paid += units.Paid; unpaid += units.Unpaid; pending += units.Pending; }
                // A session still open today counts as worked; an unclosed one on a past day does not.
                days.Add(new(DateOnly.FromDateTime(date), calendar.GetValueOrDefault(date, "Unconfigured"), null, employed,
                    record == true || (record == false && date >= today), units.Paid, date > today, false, units.Unpaid));
            }
            var totals = MonthSummary.Count(days, DateOnly.FromDateTime(today));
            rows.Add(new(employee.Id, employee.EmployeeCode, employee.FullName, totals.DaysWorked, totals.AbsentDays, paid, unpaid, pending,
                totals.WeeklyOffs, totals.Holidays, totals.NoShiftDays));
        }
        await tx.CommitAsync(ct);
        return new(year, month, Text(from), Text(to), Text(today), rows.ToArray());
    }

    private static string Text(DateTime date) => date.ToString("yyyy-MM-dd", global::System.Globalization.CultureInfo.InvariantCulture);
    private sealed class EmployeeRow
    {
        public Guid Id { get; set; }
        public string EmployeeCode { get; set; } = "";
        public string FullName { get; set; } = "";
        public DateTime JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
    }
}
