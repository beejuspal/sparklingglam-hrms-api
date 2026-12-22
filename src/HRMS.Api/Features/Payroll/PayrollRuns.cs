using System.Data.Common;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Payroll;
using HRMS.Infrastructure.PayslipNotifications;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Payroll;

public sealed partial class PayrollService
{
    private const string RunColumns = """
        r.Id,r.BsYear,r.BsMonth,r.FiscalYear,r.FromDate,r.ToDate,r.MonthDays,r.Status,r.WarningsJson,r.CreatedByUserId,r.SubmittedByUserId,r.SubmittedAtUtc,
        r.ApprovedByUserId,r.ApprovedAtUtc,r.CalculatedAtUtc,r.Version,
        (SELECT COUNT(*) FROM payroll.RunLines l WHERE l.OrganizationId=r.OrganizationId AND l.RunId=r.Id) EmployeeCount,
        (SELECT COALESCE(SUM(l.Gross),0) FROM payroll.RunLines l WHERE l.OrganizationId=r.OrganizationId AND l.RunId=r.Id) TotalGross,
        (SELECT COALESCE(SUM(l.Net),0) FROM payroll.RunLines l WHERE l.OrganizationId=r.OrganizationId AND l.RunId=r.Id) TotalNet
        """;
    private const string LineColumns = "l.Id,l.EmployeeId,e.EmployeeCode,e.FirstName+' '+e.LastName EmployeeName,l.PaidDays,l.AbsentDays,l.UnpaidLeaveDays,l.BasicMonthly,l.EarnedBasic,l.Allowances,l.IncludeFestival,l.FestivalAmount,l.Festival,l.Gross,l.SsfEmployee,l.SsfEmployer,l.Cit,l.Tds,l.OtherDeductions,l.TotalDeductions,l.Net,l.ItemsJson,l.WarningsJson,l.AdjustmentDays,l.AdjustmentReason";
    private const string LineJoin = "payroll.RunLines l JOIN people.Employees e ON e.OrganizationId=l.OrganizationId AND e.Id=l.EmployeeId";

    public async Task<PayrollRunItem[]> RunsAsync(MeResponse me, CancellationToken ct)
    {
        Require(me, "salary.manage", "payroll.approve");
        await using var c = await connections.OpenAsync(ct);
        var zone = await ZoneAsync(c, null, ct);
        return (await c.QueryAsync<RunRow>(Cmd($"SELECT {RunColumns} FROM payroll.Runs r WHERE r.OrganizationId=@Org ORDER BY r.BsYear DESC,r.BsMonth DESC;", new { Org }, null, ct))).Select(row => row.Item(zone, Now)).ToArray();
    }

    public async Task<PayrollRunDetail> RunAsync(MeResponse me, Guid id, CancellationToken ct)
    {
        Require(me, "salary.manage", "payroll.approve");
        await using var c = await connections.OpenAsync(ct);
        return await DetailAsync(c, null, id, ct);
    }

    public async Task<PayrollRunDetail> CreateRunAsync(MeResponse me, PayrollRunCreate input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        (DateOnly From, DateOnly To) month;
        try { month = NepalFiscalYear.Month(input.BsYear, input.BsMonth); }
        catch (ArgumentOutOfRangeException) { throw PeopleFailure.Invalid(); }
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        if (NepalFiscalYear.IsFutureMonth(input.BsYear, input.BsMonth, DateOnly.FromDateTime(await TodayAsync(c, tx, ct))))
            throw PeopleFailure.Conflict("Payroll can't be created for a future month. Create it once the month has started.");
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM payroll.Runs WITH(UPDLOCK,HOLDLOCK) WHERE OrganizationId=@Org AND BsYear=@Year AND BsMonth=@Month;", new { Org, Year = input.BsYear, Month = input.BsMonth }, tx, ct)) > 0)
            throw PeopleFailure.Conflict("A payroll run already exists for this month. Open it instead.");
        var id = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("""
            INSERT payroll.Runs(Id,OrganizationId,BsYear,BsMonth,FiscalYear,FromDate,ToDate,MonthDays,Status,WarningsJson,CreatedByUserId,CreatedAtUtc,CalculatedAtUtc,UpdatedAtUtc)
            VALUES(@Id,@Org,@Year,@Month,@Fiscal,@From,@To,@Days,'Draft','[]',@User,@Now,@Now,@Now);
            """, new { Id = id, Org, Year = input.BsYear, Month = input.BsMonth, Fiscal = NepalFiscalYear.OfMonth(input.BsYear, input.BsMonth), From = month.From.ToDateTime(TimeOnly.MinValue), To = month.To.ToDateTime(TimeOnly.MinValue), Days = month.To.DayNumber - month.From.DayNumber + 1, User = me.Id, Now }, tx, ct));
        await CalculateAsync(c, tx, id, ct);
        await HistoryAsync(c, tx, id, me.Id, "Created", null, ct);
        var result = await DetailAsync(c, tx, id, ct);
        await tx.CommitAsync(ct); return result;
    }

    public async Task<PayrollRunDetail> RecalculateAsync(MeResponse me, Guid id, PayrollRunAction input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var run = await LockedRunAsync(c, tx, id, input.Version, ct);
        if (run.Status != "Draft") throw PeopleFailure.Conflict("Only a draft payroll run can be recalculated.");
        await CalculateAsync(c, tx, id, ct);
        await HistoryAsync(c, tx, id, me.Id, "Recalculated", null, ct);
        var result = await DetailAsync(c, tx, id, ct);
        await tx.CommitAsync(ct); return result;
    }

    /// <summary>Turn the optional festival allowance on or off for one employee in a draft run. Default amount is one month's basic.</summary>
    public async Task<PayrollRunDetail> SetFestivalAsync(MeResponse me, Guid id, Guid employee, FestivalInput input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        if (input.Amount is { } amount) Amount(amount);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var run = await LockedRunAsync(c, tx, id, input.Version, ct);
        if (run.Status != "Draft") throw PeopleFailure.Conflict("The festival allowance can only be changed while the payroll run is a draft.");
        var changed = await c.ExecuteAsync(Cmd("UPDATE payroll.RunLines SET IncludeFestival=@Include,FestivalAmount=@Amount WHERE OrganizationId=@Org AND RunId=@Run AND EmployeeId=@Employee;",
            new { Org, Run = id, Employee = employee, input.Include, Amount = input.Include ? input.Amount : null }, tx, ct));
        if (changed == 0) throw PeopleFailure.Missing();
        await CalculateAsync(c, tx, id, ct);
        await HistoryAsync(c, tx, id, me.Id, "FestivalChanged", null, ct);
        var result = await DetailAsync(c, tx, id, ct);
        await tx.CommitAsync(ct); return result;
    }

    public async Task<GoLiveItem> GoLiveAsync(MeResponse me, CancellationToken ct)
    {
        Require(me, "salary.manage", "payroll.approve");
        await using var c = await connections.OpenAsync(ct);
        var date = await c.ExecuteScalarAsync<DateTime?>(new CommandDefinition("SELECT GoLiveDate FROM org.Organizations WHERE Id=@Org;", new { Org }, cancellationToken: ct));
        return new GoLiveItem(date?.ToString("yyyy-MM-dd"));
    }

    /// <summary>Sets the day the organization started using the system. Refused once a run has been submitted, because earlier runs were calculated with the old date.</summary>
    public async Task<GoLiveItem> SetGoLiveAsync(MeResponse me, GoLiveInput input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        DateTime? date = null;
        if (!string.IsNullOrWhiteSpace(input.Date))
        {
            if (!DateOnly.TryParseExact(input.Date, "yyyy-MM-dd", out var parsed) || parsed.Year < 2020 || parsed.Year > 2100) throw PeopleFailure.Invalid();
            date = parsed.ToDateTime(TimeOnly.MinValue);
        }
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM payroll.Runs WHERE OrganizationId=@Org AND Status<>'Draft';", new { Org }, tx, ct)) > 0)
            throw PeopleFailure.Conflict("The go-live date can't change after a payroll run has been submitted or approved.");
        await c.ExecuteAsync(Cmd("UPDATE org.Organizations SET GoLiveDate=@Date WHERE Id=@Org;", new { Org, Date = date }, tx, ct));
        await tx.CommitAsync(ct);
        return new GoLiveItem(date?.ToString("yyyy-MM-dd"));
    }

    public async Task<PayrollRunDetail> AdjustPaidDaysAsync(MeResponse me, Guid id, Guid employee, PaidDaysAdjustmentInput input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        var reason = Text(input.Reason, 500, required: input.Days != 0);
        if (input.Days is < -31 or > 31 || input.Days * 2 != decimal.Round(input.Days * 2)) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var run = await LockedRunAsync(c, tx, id, input.Version, ct);
        if (run.Status != "Draft") throw PeopleFailure.Conflict("Paid days can only be adjusted while the payroll run is a draft.");
        var changed = await c.ExecuteAsync(Cmd("UPDATE payroll.RunLines SET AdjustmentDays=@Days,AdjustmentReason=@Reason WHERE OrganizationId=@Org AND RunId=@Run AND EmployeeId=@Employee;",
            new { Org, Run = id, Employee = employee, input.Days, Reason = input.Days == 0 ? null : reason }, tx, ct));
        if (changed == 0) throw PeopleFailure.Missing();
        await CalculateAsync(c, tx, id, ct);
        await HistoryAsync(c, tx, id, me.Id, "PaidDaysAdjusted", input.Days == 0 ? "Adjustment removed" : $"{input.Days:+0.#;-0.#} day(s): {reason}", ct);
        var result = await DetailAsync(c, tx, id, ct);
        await tx.CommitAsync(ct); return result;
    }

    public async Task<PayrollRunDetail> TransitionAsync(MeResponse me, Guid id, string action, PayrollRunAction input, CancellationToken ct)
    {
        var remarks = Text(input.Remarks, 2000, required: action == "Reject");
        if (action == "Submit") Require(me, "salary.manage");
        else if (action is "Approve" or "Reject") Require(me, "payroll.approve");
        else throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        if (action == "Approve") await PayrollPeriodLock.LockForApprovalAsync(c, tx, Org, ct);
        var run = await LockedRunAsync(c, tx, id, input.Version, ct);
        if (action is "Submit" or "Approve" && !NepalFiscalYear.HasEnded(run.BsYear, run.BsMonth, DateOnly.FromDateTime(await TodayAsync(c, tx, ct))))
            throw PeopleFailure.Conflict($"This month has not ended yet. Payroll can be {(action == "Submit" ? "submitted" : "approved")} from the day after the month's last day.");
        if (action == "Submit" && run.NeedsRecalculation(await ZoneAsync(c, tx, ct), Now))
            throw new PeopleFailure("payroll_recalculation_required", 409, "This draft was calculated before the month ended. Recalculate it so the final attendance and leave are used, then submit.");
        switch (action)
        {
            case "Submit":
                if (run.Status != "Draft") throw PeopleFailure.Conflict("Only a draft payroll run can be submitted.");
                if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM payroll.RunLines WHERE OrganizationId=@Org AND RunId=@Id;", new { Org, Id = id }, tx, ct)) == 0)
                    throw PeopleFailure.Conflict("This payroll run has no employees. Add salary structures and recalculate first.");
                await c.ExecuteAsync(Cmd("UPDATE payroll.Runs SET Status='Submitted',SubmittedByUserId=@User,SubmittedAtUtc=@Now,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, User = me.Id, Now }, tx, ct));
                break;
            case "Approve":
                if (run.Status != "Submitted") throw PeopleFailure.Conflict("Only a submitted payroll run can be approved.");
                if (run.SubmittedByUserId == me.Id) throw Forbidden("The person who submitted a payroll run cannot approve it.");
                await c.ExecuteAsync(Cmd("UPDATE payroll.Runs SET Status='Approved',ApprovedByUserId=@User,ApprovedAtUtc=@Now,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, User = me.Id, Now }, tx, ct));
                await PayslipEmailOutbox.QueueAsync(c, tx, Org, id, Now, ct);
                break;
            default:
                if (run.Status != "Submitted") throw PeopleFailure.Conflict("Only a submitted payroll run can be rejected.");
                await c.ExecuteAsync(Cmd("UPDATE payroll.Runs SET Status='Draft',SubmittedByUserId=NULL,SubmittedAtUtc=NULL,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, Now }, tx, ct));
                break;
        }
        await HistoryAsync(c, tx, id, me.Id, action switch { "Submit" => "Submitted", "Approve" => "Approved", _ => "Rejected" }, remarks.Length == 0 ? null : remarks, ct);
        var result = await DetailAsync(c, tx, id, ct);
        await tx.CommitAsync(ct); return result;
    }

    /// <summary>(Re)builds every line of a draft run from current salary, calendar, attendance and approved leave. Festival choices are kept.</summary>
    private async Task CalculateAsync(SqlConnection c, DbTransaction tx, Guid id, CancellationToken ct)
    {
        var run = await c.QuerySingleAsync<RunRow>(Cmd($"SELECT {RunColumns} FROM payroll.Runs r WHERE r.OrganizationId=@Org AND r.Id=@Id;", new { Org, Id = id }, tx, ct));
        var from = run.FromDate; var to = run.ToDate;
        var settingsItem = await LoadSettingsAsync(c, tx, run.FiscalYear, ct);
        if (settingsItem.SettingsFromFiscalYear is null) throw PeopleFailure.Conflict($"Save payroll settings (SSF rates) for FY {NepalFiscalYear.Label(run.FiscalYear)} before running payroll.");
        var settings = new PayrollSettings(settingsItem.SsfEmployeeRate, settingsItem.SsfEmployerRate, settingsItem.SsfExemptsFirstSlab, settingsItem.RetirementDeductionCap);
        var festival = (await c.QueryAsync<(Guid EmployeeId, bool Include, decimal? Amount, decimal AdjustmentDays, string? AdjustmentReason)>(Cmd("SELECT EmployeeId,IncludeFestival,FestivalAmount,AdjustmentDays,AdjustmentReason FROM payroll.RunLines WHERE OrganizationId=@Org AND RunId=@Id;", new { Org, Id = id }, tx, ct)))
            .ToDictionary(row => row.EmployeeId);
        await c.ExecuteAsync(Cmd("DELETE payroll.RunLines WHERE OrganizationId=@Org AND RunId=@Id;", new { Org, Id = id }, tx, ct));

        var employees = (await c.QueryAsync<EmployeeRow>(Cmd("SELECT Id,EmployeeCode,FirstName+' '+LastName FullName,Status,JoiningDate,LeavingDate FROM people.Employees WHERE OrganizationId=@Org AND JoiningDate<=@To AND (LeavingDate IS NULL OR LeavingDate>=@From) AND (Status='Active' OR LeavingDate IS NOT NULL) ORDER BY EmployeeCode;", new { Org, From = from, To = to }, tx, ct))).ToArray();
        var structures = (await StructuresAsync(c, tx, null, to, ct)).GroupBy(item => item.EmployeeId).ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.EffectiveFrom, StringComparer.Ordinal).First());
        // Completeness is 'Open' while a session has no check-out; approved corrections and early-checkout approvals close it.
        var attended = (await c.QueryAsync<(Guid EmployeeId, DateTime Date, bool Complete)>(Cmd("SELECT EmployeeId,WorkingDate,CAST(CASE WHEN Completeness='Complete' THEN 1 ELSE 0 END AS bit) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND WorkingDate BETWEEN @From AND @To;", new { Org, From = from, To = to }, tx, ct)))
            .ToDictionary(row => (row.EmployeeId, row.Date), row => row.Complete);
        var leave = (await c.QueryAsync<(Guid EmployeeId, DateTime Date, decimal Paid, decimal Unpaid)>(Cmd("""
            SELECT d.EmployeeId,d.BusinessDate,SUM(CASE WHEN COALESCE(t.IsPaid,1)=1 THEN d.RequestedUnits ELSE 0 END),SUM(CASE WHEN t.IsPaid=0 THEN d.RequestedUnits ELSE 0 END)
            FROM [leave].SimpleRequestDays d JOIN [leave].SimpleRequests r ON r.OrganizationId=d.OrganizationId AND r.Id=d.RequestId
            LEFT JOIN [leave].Types t ON t.OrganizationId=r.OrganizationId AND t.Id=r.LeaveTypeId
            WHERE d.OrganizationId=@Org AND r.Status='Approved' AND d.BusinessDate BETWEEN @From AND @To GROUP BY d.EmployeeId,d.BusinessDate;
            """, new { Org, From = from, To = to }, tx, ct))).ToDictionary(row => (row.EmployeeId, row.Date), row => (row.Paid, row.Unpaid));
        var slabs = (await c.QueryAsync<SlabRow>(Cmd("SELECT TaxStatus,UpperLimit,Rate FROM payroll.TaxSlabs WHERE OrganizationId=@Org AND FiscalYear=@Year ORDER BY TaxStatus,SortOrder;", new { Org, Year = run.FiscalYear }, tx, ct)))
            .GroupBy(row => row.TaxStatus).ToDictionary(group => group.Key, group => group.Select(row => new TaxSlab(row.UpperLimit, row.Rate)).ToArray());
        var today = await TodayAsync(c, tx, ct);
        var goLive = await c.ExecuteScalarAsync<DateTime?>(Cmd("SELECT GoLiveDate FROM org.Organizations WHERE Id=@Org;", new { Org }, tx, ct));
        await SchedulingGate.LockReadAsync(c, tx, Org, ct);

        var runWarnings = new List<string>();
        if (slabs.Count == 0) runWarnings.Add($"No income tax slabs are configured for FY {NepalFiscalYear.Label(run.FiscalYear)}, so TDS is 0 for everyone.");
        var missing = employees.Where(employee => !structures.ContainsKey(employee.Id)).Select(employee => employee.EmployeeCode).ToArray();
        if (missing.Length > 0) runWarnings.Add($"No salary structure, not included: {string.Join(", ", missing)}.");
        if (goLive is { } live && live > from && live <= to) runWarnings.Add($"Days before the go-live date ({live:yyyy-MM-dd} AD) are not counted. Use Adjust paid days on each line for the earlier days of this month.");
        if (to >= today) runWarnings.Add("This month has not ended. Future working days are counted as paid; recalculate after the month ends.");

        foreach (var employee in employees.Where(employee => structures.ContainsKey(employee.Id)))
        {
            var structure = structures[employee.Id];
            var warnings = new List<string>();
            Dictionary<DateTime, (string Kind, bool? IsPaid)> calendar;
            try
            {
                calendar = (await scheduling.ResolveCalendarAsync(c, tx, employee.Id, from, to, ct)).Days
                    .ToDictionary(day => Date(day.Date), day => (day.Kind, day.IsPaid));
            }
            catch (PeopleFailure)
            {
                calendar = []; warnings.Add("The work calendar could not be resolved; every day was counted as paid.");
            }
            var days = new List<PayDay>();
            for (var date = from; date <= to; date = date.AddDays(1))
            {
                var kind = calendar.TryGetValue(date, out var value) ? value : ("Unconfigured", null);
                var employed = date >= employee.JoiningDate && (goLive is null || date >= goLive) && (employee.LeavingDate is null || date <= employee.LeavingDate);
                var record = attended.TryGetValue((employee.Id, date), out var complete) ? complete : (bool?)null;
                var leaveUnits = leave.GetValueOrDefault((employee.Id, date));
                // A session still open today is not penalised; an unclosed session on a past day is.
                days.Add(new(DateOnly.FromDateTime(date), kind.Item1, kind.Item2, employed, record == true || (record == false && date >= today),
                    leaveUnits.Paid, date > today, record == false && date < today, leaveUnits.Unpaid));
            }
            var paid = PaidDays.Count(days);
            if (paid.AbsentDays > 0) warnings.Add($"{paid.AbsentDays:0.#} working day(s) without attendance or approved leave are unpaid.");
            if (paid.NoCheckOutDays > 0) warnings.Add($"{paid.NoCheckOutDays:0.#} of those day(s) have a check-in but no check-out. The employee can request an attendance correction; recalculate after it is approved.");
            if (paid.UnpaidLeaveDays > 0) warnings.Add($"{paid.UnpaidLeaveDays:0.#} day(s) of approved unpaid leave are not paid.");
            if (paid.UnconfiguredDays > 0) warnings.Add($"{paid.UnconfiguredDays} day(s) have no confirmed work calendar and were counted as paid.");
            var choice = festival.GetValueOrDefault(employee.Id);
            var paidDays = Math.Clamp(paid.PaidDays + choice.AdjustmentDays, 0m, run.MonthDays);
            if (choice.AdjustmentDays != 0) warnings.Add($"HR adjusted paid days by {choice.AdjustmentDays:+0.#;-0.#}: {choice.AdjustmentReason}");
            var festivalAmount = choice.Include ? choice.Amount ?? structure.BasicMonthly : (decimal?)null;
            var result = PayrollCalculator.Calculate(new(run.MonthDays, paidDays, structure.BasicMonthly,
                structure.Allowances.Select(item => new PayComponent(item.Name, item.Amount)).ToArray(),
                structure.Deductions.Select(item => new PayComponent(item.Name, item.Amount)).ToArray(),
                structure.SsfEnrolled, structure.CitMonthly, festivalAmount, slabs.GetValueOrDefault(structure.TaxStatus) ?? [], settings));
            warnings.AddRange(result.Warnings);
            await c.ExecuteAsync(Cmd("""
                INSERT payroll.RunLines(Id,OrganizationId,RunId,EmployeeId,StructureId,PaidDays,AbsentDays,UnpaidLeaveDays,BasicMonthly,EarnedBasic,Allowances,IncludeFestival,FestivalAmount,Festival,Gross,
                    SsfEmployee,SsfEmployer,Cit,Tds,OtherDeductions,TotalDeductions,Net,ItemsJson,WarningsJson,AdjustmentDays,AdjustmentReason)
                VALUES(NEWID(),@Org,@Run,@Employee,@Structure,@Paid,@Absent,@UnpaidLeave,@Basic,@EarnedBasic,@Allowances,@Include,@FestivalAmount,@Festival,@Gross,
                    @SsfEmployee,@SsfEmployer,@Cit,@Tds,@Other,@Total,@Net,@Items,@Warnings,@AdjustmentDays,@AdjustmentReason);
                """, new
            {
                Org,
                Run = id,
                Employee = employee.Id,
                Structure = structure.Id,
                Paid = paidDays,
                Absent = paid.AbsentDays,
                UnpaidLeave = paid.UnpaidLeaveDays,
                Basic = structure.BasicMonthly,
                result.EarnedBasic,
                result.Allowances,
                Include = choice.Include,
                FestivalAmount = choice.Include ? choice.Amount : null,
                result.Festival,
                result.Gross,
                result.SsfEmployee,
                result.SsfEmployer,
                result.Cit,
                result.Tds,
                Other = result.OtherDeductions,
                Total = result.TotalDeductions,
                result.Net,
                Items = JsonSerializer.Serialize(result.Lines, Json),
                Warnings = JsonSerializer.Serialize(warnings, Json),
                choice.AdjustmentDays,
                choice.AdjustmentReason
            }, tx, ct));
        }
        await c.ExecuteAsync(Cmd("UPDATE payroll.Runs SET WarningsJson=@Warnings,CalculatedAtUtc=@Now,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, Warnings = JsonSerializer.Serialize(runWarnings, Json), Now }, tx, ct));
    }

    private async Task<RunRow> LockedRunAsync(SqlConnection c, DbTransaction tx, Guid id, string version, CancellationToken ct)
    {
        var expected = Version(version);
        var run = await c.QuerySingleOrDefaultAsync<RunRow>(Cmd($"SELECT {RunColumns} FROM payroll.Runs r WITH(UPDLOCK,HOLDLOCK) WHERE r.OrganizationId=@Org AND r.Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
        if (!run.Version.AsSpan().SequenceEqual(expected)) throw PeopleFailure.Stale();
        return run;
    }

    private async Task<PayrollRunDetail> DetailAsync(SqlConnection c, DbTransaction? tx, Guid id, CancellationToken ct)
    {
        var run = await c.QuerySingleOrDefaultAsync<RunRow>(Cmd($"SELECT {RunColumns} FROM payroll.Runs r WHERE r.OrganizationId=@Org AND r.Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
        var zone = await ZoneAsync(c, tx, ct);
        var lines = (await c.QueryAsync<LineRow>(Cmd($"SELECT {LineColumns} FROM {LineJoin} WHERE l.OrganizationId=@Org AND l.RunId=@Id ORDER BY e.EmployeeCode;", new { Org, Id = id }, tx, ct))).Select(row => row.Item()).ToArray();
        var history = (await c.QueryAsync<PayrollHistoryItem>(Cmd("SELECT ActorUserId,Action,Remarks,CreatedAtUtc FROM payroll.RunHistory WHERE OrganizationId=@Org AND RunId=@Id ORDER BY CreatedAtUtc,Id;", new { Org, Id = id }, tx, ct)))
            .Select(item => item with { CreatedAtUtc = Utc(item.CreatedAtUtc) }).ToArray();
        return new(run.Item(zone, Now), lines, history);
    }

    private Task HistoryAsync(SqlConnection c, DbTransaction tx, Guid run, Guid actor, string action, string? remarks, CancellationToken ct) =>
        c.ExecuteAsync(Cmd("INSERT payroll.RunHistory(Id,OrganizationId,RunId,ActorUserId,Action,Remarks,CreatedAtUtc) VALUES(NEWID(),@Org,@Run,@Actor,@Action,@Remarks,@Now);", new { Org, Run = run, Actor = actor, Action = action, Remarks = remarks, Now }, tx, ct));

    private sealed class RunRow
    {
        public Guid Id { get; set; }
        public int BsYear { get; set; }
        public int BsMonth { get; set; }
        public int FiscalYear { get; set; }
        public DateTime FromDate { get; set; }
        public DateTime ToDate { get; set; }
        public int MonthDays { get; set; }
        public string Status { get; set; } = ""; public string WarningsJson { get; set; } = "[]"; public Guid CreatedByUserId { get; set; }
        public Guid? SubmittedByUserId { get; set; }
        public DateTime? SubmittedAtUtc { get; set; }
        public Guid? ApprovedByUserId { get; set; }
        public DateTime? ApprovedAtUtc { get; set; }
        public DateTime CalculatedAtUtc { get; set; }
        public byte[] Version { get; set; } = []; public int EmployeeCount { get; set; }
        public decimal TotalGross { get; set; }
        public decimal TotalNet { get; set; }
        /// <summary>NeedsRecalculation: a draft whose last calculation was on or before its last day, now that the month has ended.</summary>
        public PayrollRunItem Item(TimeZoneInfo zone, DateTime nowUtc) => new(Id, BsYear, BsMonth, FiscalYear, Day(FromDate), Day(ToDate), MonthDays, Status, JsonSerializer.Deserialize<string[]>(WarningsJson, Json) ?? [],
            EmployeeCount, TotalGross, TotalNet, CreatedByUserId, SubmittedByUserId, Utc(SubmittedAtUtc), ApprovedByUserId, Utc(ApprovedAtUtc), Utc(CalculatedAtUtc), Convert.ToBase64String(Version), ToDate < LocalDate(nowUtc, zone), NeedsRecalculation(zone, nowUtc));
        public bool NeedsRecalculation(TimeZoneInfo zone, DateTime nowUtc) => Status == "Draft" && ToDate < LocalDate(nowUtc, zone) && LocalDate(CalculatedAtUtc, zone) <= ToDate;
    }

    private sealed class LineRow
    {
        public Guid Id { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeCode { get; set; } = ""; public string EmployeeName { get; set; } = "";
        public decimal PaidDays { get; set; }
        public decimal AbsentDays { get; set; }
        public decimal UnpaidLeaveDays { get; set; }
        public decimal BasicMonthly { get; set; }
        public decimal EarnedBasic { get; set; }
        public decimal Allowances { get; set; }
        public bool IncludeFestival { get; set; }
        public decimal? FestivalAmount { get; set; }
        public decimal Festival { get; set; }
        public decimal Gross { get; set; }
        public decimal SsfEmployee { get; set; }
        public decimal SsfEmployer { get; set; }
        public decimal Cit { get; set; }
        public decimal Tds { get; set; }
        public decimal OtherDeductions { get; set; }
        public decimal TotalDeductions { get; set; }
        public decimal Net { get; set; }
        public string ItemsJson { get; set; } = "[]"; public string WarningsJson { get; set; } = "[]";
        public decimal AdjustmentDays { get; set; }
        public string? AdjustmentReason { get; set; }
        public PayrollLineItem Item() => new(Id, EmployeeId, EmployeeCode, EmployeeName, PaidDays, AbsentDays, BasicMonthly, EarnedBasic, Allowances, IncludeFestival, FestivalAmount, Festival, Gross,
            SsfEmployee, SsfEmployer, Cit, Tds, OtherDeductions, TotalDeductions, Net, JsonSerializer.Deserialize<PayLine[]>(ItemsJson, Json) ?? [], JsonSerializer.Deserialize<string[]>(WarningsJson, Json) ?? [], UnpaidLeaveDays, AdjustmentDays, AdjustmentReason);
    }
}
