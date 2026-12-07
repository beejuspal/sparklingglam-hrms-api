using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Leave;
using HRMS.Infrastructure.Payroll;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Leave;

/// <summary>Leave types (Casual, Sick, Bereavement) and per-fiscal-year balances: entitlement minus approved working days.</summary>
public sealed partial class SimpleLeaveService
{
    public async Task<LeaveTypeItem[]> TypesAsync(MeResponse me, CancellationToken ct)
    {
        var all = Can(me, "leave.manage");
        await using var c = await connections.OpenAsync(ct);
        var rows = await c.QueryAsync<TypeRow>(Cmd("SELECT Id,Code,Name,YearlyDays,ExceedPolicy,IsActive,Version FROM [leave].Types WHERE OrganizationId=@Org AND (@All=1 OR IsActive=1) ORDER BY Name;", new { Org, All = all }, null, ct));
        return rows.Select(row => row.Item()).ToArray();
    }

    public async Task<LeaveTypeItem> UpdateTypeAsync(MeResponse me, Guid id, LeaveTypeUpdate input, CancellationToken ct)
    {
        Require(me, "leave.manage");
        if (input.YearlyDays is < 0 or > 366 || decimal.Round(input.YearlyDays * 2) != input.YearlyDays * 2) throw PeopleFailure.Invalid();
        var expected = Version(input.Version);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var changed = await c.ExecuteAsync(Cmd("UPDATE [leave].Types SET YearlyDays=@Days WHERE OrganizationId=@Org AND Id=@Id AND Version=@Version;", new { Org, Id = id, Days = input.YearlyDays, Version = expected }, tx, ct));
        var row = await TypeAsync(c, tx, id, ct) ?? throw PeopleFailure.Missing();
        if (changed == 0) throw PeopleFailure.Stale();
        await tx.CommitAsync(ct); return row.Item();
    }

    public async Task<LeaveBalanceItem[]> BalancesAsync(MeResponse me, Guid employee, string? dateText, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await RequireReadAsync(c, tx, me, employee, ct);
        var date = dateText is null ? await TodayAsync(c, tx, ct) : Date(dateText);
        var fiscalYear = NepalFiscalYear.Of(DateOnly.FromDateTime(date));
        var types = (await c.QueryAsync<TypeRow>(Cmd("SELECT Id,Code,Name,YearlyDays,ExceedPolicy,IsActive,Version FROM [leave].Types WHERE OrganizationId=@Org AND IsActive=1 ORDER BY Name;", new { Org }, tx, ct))).ToArray();
        var result = new List<LeaveBalanceItem>();
        foreach (var type in types) result.Add(await BalanceAsync(c, tx, employee, type, fiscalYear, ct));
        await tx.CommitAsync(ct); return result.ToArray();
    }

    private async Task<(LeaveBalanceItem[] Balances, bool Exceeds)> CheckBalanceAsync(SqlConnection c, DbTransaction tx, Guid employee, TypeRow type, LeaveQuoteDay[] days, CancellationToken ct)
    {
        var balances = new List<LeaveBalanceItem>(); var exceeds = false;
        foreach (var year in days.GroupBy(day => NepalFiscalYear.Of(DateOnly.Parse(day.Date, global::System.Globalization.CultureInfo.InvariantCulture))))
        {
            var balance = await BalanceAsync(c, tx, employee, type, year.Key, ct);
            balances.Add(balance);
            exceeds |= SimpleLeaveRules.ExceedsBalance(balance.Entitlement, balance.Used, balance.Pending, year.Sum(day => day.WorkingUnits ?? day.RequestedUnits));
        }
        return (balances.ToArray(), exceeds);
    }

    private async Task<LeaveBalanceItem> BalanceAsync(SqlConnection c, DbTransaction tx, Guid employee, TypeRow type, int fiscalYear, CancellationToken ct)
    {
        var (from, to) = NepalFiscalYear.Range(fiscalYear);
        var usage = (await c.QueryAsync<(string Status, decimal Units)>(Cmd("""
            SELECT r.Status,SUM(COALESCE(d.WorkingUnits,d.RequestedUnits)) Units FROM [leave].SimpleRequestDays d
            JOIN [leave].SimpleRequests r ON r.OrganizationId=d.OrganizationId AND r.Id=d.RequestId
            WHERE d.OrganizationId=@Org AND d.EmployeeId=@Employee AND r.LeaveTypeId=@Type AND r.Status IN ('Approved','Pending') AND d.BusinessDate BETWEEN @From AND @To
            GROUP BY r.Status;
            """, new { Org, Employee = employee, Type = type.Id, From = from.ToDateTime(TimeOnly.MinValue), To = to.ToDateTime(TimeOnly.MinValue) }, tx, ct))).ToArray();
        var used = usage.Where(row => row.Status == "Approved").Sum(row => row.Units);
        var pending = usage.Where(row => row.Status == "Pending").Sum(row => row.Units);
        return new(type.Id, type.Code, type.Name, fiscalYear, NepalFiscalYear.Label(fiscalYear), type.YearlyDays, used, pending, type.YearlyDays - used, type.ExceedPolicy);
    }

    private Task<TypeRow?> TypeAsync(SqlConnection c, DbTransaction? tx, Guid id, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<TypeRow>(Cmd("SELECT Id,Code,Name,YearlyDays,ExceedPolicy,IsActive,Version FROM [leave].Types WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct));

    private sealed class TypeRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public decimal YearlyDays { get; set; }
        public string ExceedPolicy { get; set; } = "Block";
        public bool IsActive { get; set; }
        public byte[] Version { get; set; } = [];
        public LeaveTypeItem Item() => new(Id, Code, Name, YearlyDays, ExceedPolicy, IsActive, Convert.ToBase64String(Version));
    }
}
