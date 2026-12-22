using System.Globalization;
using System.Text;
using Dapper;
using HRMS.Api.Features.Authentication;

namespace HRMS.Api.Features.Payroll;

/// <summary>CSV of one payroll run for the bank transfer and for tax and SSF filing. Opens directly in Excel.</summary>
public sealed partial class PayrollService
{
    public async Task<(string FileName, byte[] Content)> ExportRunAsync(MeResponse me, Guid id, CancellationToken ct)
    {
        Require(me, "salary.manage", "payroll.approve");
        await using var c = await connections.OpenAsync(ct);
        var detail = await DetailAsync(c, null, id, ct);
        var people = (await c.QueryAsync<PayeeRow>(Cmd("SELECT Id,PanNumber,SsfNumber,BankName,BankAccountName,BankAccountNumber FROM people.Employees WHERE OrganizationId=@Org;", new { Org }, null, ct))).ToDictionary(row => row.Id);
        var csv = new StringBuilder("\uFEFF");
        csv.AppendLine(string.Join(',', new[] { "Employee code", "Employee", "PAN", "SSF number", "Bank", "Account name", "Account number", "Paid days", "Absent days", "Unpaid leave days", "Basic earned", "Allowances", "Festival", "Gross", "SSF employee", "SSF employer", "CIT", "TDS", "Other deductions", "Total deductions", "Net pay", "Status" }));
        foreach (var line in detail.Lines)
        {
            people.TryGetValue(line.EmployeeId, out var p);
            csv.AppendLine(string.Join(',', new[]
            {
                Cell(line.EmployeeCode), Cell(line.EmployeeName), Cell(p?.PanNumber), Cell(p?.SsfNumber), Cell(p?.BankName), Cell(p?.BankAccountName), Cell(p?.BankAccountNumber),
                Num(line.PaidDays), Num(line.AbsentDays), Num(line.UnpaidLeaveDays), Num(line.EarnedBasic), Num(line.Allowances), Num(line.Festival), Num(line.Gross),
                Num(line.SsfEmployee), Num(line.SsfEmployer), Num(line.Cit), Num(line.Tds), Num(line.OtherDeductions), Num(line.TotalDeductions), Num(line.Net), Cell(detail.Run.Status),
            }));
        }
        return ($"payroll-{detail.Run.BsYear}-{detail.Run.BsMonth:00}.csv", new UTF8Encoding(false).GetBytes(csv.ToString()));
    }

    private static string Num(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Quotes a text cell and defuses spreadsheet formulas (a leading = + - @ would otherwise run in Excel).</summary>
    internal static string Cell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var text = value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + value : value;
        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    private sealed class PayeeRow
    {
        public Guid Id { get; set; }
        public string? PanNumber { get; set; }
        public string? SsfNumber { get; set; }
        public string? BankName { get; set; }
        public string? BankAccountName { get; set; }
        public string? BankAccountNumber { get; set; }
    }
}
