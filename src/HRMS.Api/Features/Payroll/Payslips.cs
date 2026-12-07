using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;

namespace HRMS.Api.Features.Payroll;

/// <summary>Employees see their own payslips once a run is approved. HR/finance (salary.manage) can open any line.</summary>
public sealed partial class PayrollService
{
    public async Task<PayslipSummary[]> MyPayslipsAsync(MeResponse me, CancellationToken ct)
    {
        Require(me, "salary.read.own");
        var employee = me.EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required.");
        await using var c = await connections.OpenAsync(ct);
        var rows = await c.QueryAsync<SummaryRow>(Cmd("""
            SELECT l.Id LineId,r.Id RunId,r.BsYear,r.BsMonth,r.FromDate,r.ToDate,l.Gross,l.TotalDeductions,l.Net,r.ApprovedAtUtc
            FROM payroll.RunLines l JOIN payroll.Runs r ON r.OrganizationId=l.OrganizationId AND r.Id=l.RunId
            WHERE l.OrganizationId=@Org AND l.EmployeeId=@Employee AND r.Status='Approved' ORDER BY r.BsYear DESC,r.BsMonth DESC;
            """, new { Org, Employee = employee }, null, ct));
        return rows.Select(row => new PayslipSummary(row.LineId, row.RunId, row.BsYear, row.BsMonth, Day(row.FromDate), Day(row.ToDate), row.Gross, row.TotalDeductions, row.Net, Utc(row.ApprovedAtUtc))).ToArray();
    }

    public async Task<PayslipDetail> PayslipAsync(MeResponse me, Guid line, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct);
        var head = await c.QuerySingleOrDefaultAsync<HeadRow>(Cmd("""
            SELECT l.EmployeeId,r.Id RunId,r.BsYear,r.BsMonth,r.FromDate,r.ToDate,r.MonthDays,r.Status,r.ApprovedAtUtc,o.Name OrganizationName
            FROM payroll.RunLines l JOIN payroll.Runs r ON r.OrganizationId=l.OrganizationId AND r.Id=l.RunId JOIN org.Organizations o ON o.Id=l.OrganizationId
            WHERE l.OrganizationId=@Org AND l.Id=@Line;
            """, new { Org, Line = line }, null, ct)) ?? throw PeopleFailure.Missing();
        var own = Can(me, "salary.read.own") && me.EmployeeId == head.EmployeeId && head.Status == "Approved";
        if (!own && !Can(me, "salary.manage")) throw PeopleFailure.Missing();
        var item = (await c.QuerySingleAsync<LineRow>(Cmd($"SELECT {LineColumns} FROM {LineJoin} WHERE l.OrganizationId=@Org AND l.Id=@Line;", new { Org, Line = line }, null, ct))).Item();
        return new(line, head.RunId, head.BsYear, head.BsMonth, Day(head.FromDate), Day(head.ToDate), head.MonthDays, head.Status, head.OrganizationName, Utc(head.ApprovedAtUtc), item);
    }

    private sealed class SummaryRow { public Guid LineId { get; set; } public Guid RunId { get; set; } public int BsYear { get; set; } public int BsMonth { get; set; } public DateTime FromDate { get; set; } public DateTime ToDate { get; set; } public decimal Gross { get; set; } public decimal TotalDeductions { get; set; } public decimal Net { get; set; } public DateTime? ApprovedAtUtc { get; set; } }
    private sealed class HeadRow { public Guid EmployeeId { get; set; } public Guid RunId { get; set; } public int BsYear { get; set; } public int BsMonth { get; set; } public DateTime FromDate { get; set; } public DateTime ToDate { get; set; } public int MonthDays { get; set; } public string Status { get; set; } = ""; public DateTime? ApprovedAtUtc { get; set; } public string OrganizationName { get; set; } = ""; }
}
