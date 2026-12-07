using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Leave;
using HRMS.Infrastructure.Payroll;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Leave;

/// <summary>
/// Leave types (Casual, Sick, Bereavement) categorise requests. All paid types share one yearly allowance per BS fiscal year:
/// balance = allowance minus approved working days of any paid type. Unpaid Leave is listed by type but never uses the pool.
/// </summary>
public sealed partial class SimpleLeaveService
{
    public async Task<LeaveTypeItem[]> TypesAsync(MeResponse me, CancellationToken ct)
    {
        var all = Can(me, "leave.manage");
        await using var c = await connections.OpenAsync(ct);
        var rows = await c.QueryAsync<TypeRow>(Cmd("SELECT Id,Code,Name,ExceedPolicy,IsActive,IsPaid FROM [leave].Types WHERE OrganizationId=@Org AND (@All=1 OR IsActive=1) ORDER BY Name;", new { Org, All = all }, null, ct));
        return rows.Select(row => row.Item()).ToArray();
    }

    public async Task<LeaveAllowance> AllowanceAsync(CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct);
        return (await AllowanceRowAsync(c, null, ct)).Item();
    }

    public async Task<LeaveAllowance> UpdateAllowanceAsync(MeResponse me, LeaveAllowanceUpdate input, CancellationToken ct)
    {
        Require(me, "leave.manage");
        if (input.YearlyDays is < 0 or > 366 || decimal.Round(input.YearlyDays * 2) != input.YearlyDays * 2) throw PeopleFailure.Invalid();
        var expected = string.IsNullOrEmpty(input.Version) ? null : Version(input.Version); // empty only before the first save
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var changed = await c.ExecuteAsync(Cmd("UPDATE [leave].Settings SET YearlyDays=@Days,UpdatedAtUtc=SYSUTCDATETIME(),UpdatedByUserId=@User WHERE OrganizationId=@Org AND Version=@Version;",
            new { Org, Days = input.YearlyDays, User = me.Id, Version = expected }, tx, ct));
        if (changed == 0 && await c.ExecuteAsync(Cmd("INSERT [leave].Settings(OrganizationId,YearlyDays,UpdatedByUserId) SELECT @Org,@Days,@User WHERE NOT EXISTS(SELECT 1 FROM [leave].Settings WHERE OrganizationId=@Org);",
            new { Org, Days = input.YearlyDays, User = me.Id }, tx, ct)) == 0) throw PeopleFailure.Stale();
        var row = await AllowanceRowAsync(c, tx, ct);
        await tx.CommitAsync(ct); return row.Item();
    }

    public async Task<LeaveBalanceItem[]> BalancesAsync(MeResponse me, Guid employee, string? dateText, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await RequireReadAsync(c, tx, me, employee, ct);
        var date = dateText is null ? await TodayAsync(c, tx, ct) : Date(dateText);
        var balance = await BalanceAsync(c, tx, employee, NepalFiscalYear.Of(DateOnly.FromDateTime(date)), ct);
        await tx.CommitAsync(ct); return [balance];
    }

    private async Task<(LeaveBalanceItem[] Balances, bool Exceeds)> CheckBalanceAsync(SqlConnection c, DbTransaction tx, Guid employee, LeaveQuoteDay[] days, CancellationToken ct)
    {
        var balances = new List<LeaveBalanceItem>(); var exceeds = false;
        foreach (var year in days.GroupBy(day => NepalFiscalYear.Of(DateOnly.Parse(day.Date, global::System.Globalization.CultureInfo.InvariantCulture))))
        {
            var balance = await BalanceAsync(c, tx, employee, year.Key, ct);
            balances.Add(balance);
            exceeds |= SimpleLeaveRules.ExceedsBalance(balance.Entitlement, balance.Used, balance.Pending, year.Sum(day => day.WorkingUnits ?? day.RequestedUnits));
        }
        return (balances.ToArray(), exceeds);
    }

    private async Task<LeaveBalanceItem> BalanceAsync(SqlConnection c, DbTransaction tx, Guid employee, int fiscalYear, CancellationToken ct)
    {
        var (from, to) = NepalFiscalYear.Range(fiscalYear);
        var allowance = await AllowanceRowAsync(c, tx, ct);
        var usage = (await c.QueryAsync<UsageRow>(Cmd("""
            SELECT r.LeaveTypeId,t.Name TypeName,COALESCE(t.IsPaid,CAST(1 AS bit)) IsPaid,r.Status,SUM(COALESCE(d.WorkingUnits,d.RequestedUnits)) Units FROM [leave].SimpleRequestDays d
            JOIN [leave].SimpleRequests r ON r.OrganizationId=d.OrganizationId AND r.Id=d.RequestId
            LEFT JOIN [leave].Types t ON t.OrganizationId=r.OrganizationId AND t.Id=r.LeaveTypeId
            WHERE d.OrganizationId=@Org AND d.EmployeeId=@Employee AND r.Status IN ('Approved','Pending') AND d.BusinessDate BETWEEN @From AND @To
            GROUP BY r.LeaveTypeId,t.Name,t.IsPaid,r.Status;
            """, new { Org, Employee = employee, From = from.ToDateTime(TimeOnly.MinValue), To = to.ToDateTime(TimeOnly.MinValue) }, tx, ct))).ToArray();
        var used = usage.Where(row => row.IsPaid && row.Status == "Approved").Sum(row => row.Units);
        var pending = usage.Where(row => row.IsPaid && row.Status == "Pending").Sum(row => row.Units);
        var byType = usage.GroupBy(row => (row.LeaveTypeId, Name: row.TypeName ?? "Leave (no type)", row.IsPaid))
            .Select(group => new LeaveTypeUsage(group.Key.LeaveTypeId, group.Key.Name,
                group.Where(row => row.Status == "Approved").Sum(row => row.Units), group.Where(row => row.Status == "Pending").Sum(row => row.Units), group.Key.IsPaid))
            .OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        return new(fiscalYear, NepalFiscalYear.Label(fiscalYear), allowance.YearlyDays, used, pending, allowance.YearlyDays - used, byType);
    }

    private async Task<AllowanceRow> AllowanceRowAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct) =>
        await c.QuerySingleOrDefaultAsync<AllowanceRow>(Cmd("SELECT YearlyDays,Version FROM [leave].Settings WHERE OrganizationId=@Org;", new { Org }, tx, ct))
        ?? new AllowanceRow { YearlyDays = DefaultYearlyDays };

    private const decimal DefaultYearlyDays = 12m;

    private Task<TypeRow?> TypeAsync(SqlConnection c, DbTransaction? tx, Guid id, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<TypeRow>(Cmd("SELECT Id,Code,Name,ExceedPolicy,IsActive,IsPaid FROM [leave].Types WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct));

    private sealed class TypeRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string ExceedPolicy { get; set; } = "Block";
        public bool IsActive { get; set; }
        public bool IsPaid { get; set; } = true;
        public LeaveTypeItem Item() => new(Id, Code, Name, ExceedPolicy, IsActive, IsPaid);
    }

    private sealed class AllowanceRow
    {
        public decimal YearlyDays { get; set; }
        public byte[] Version { get; set; } = [];
        public LeaveAllowance Item() => new(YearlyDays, Convert.ToBase64String(Version));
    }

    private sealed class UsageRow
    {
        public Guid? LeaveTypeId { get; set; }
        public string? TypeName { get; set; }
        public bool IsPaid { get; set; }
        public string Status { get; set; } = "";
        public decimal Units { get; set; }
    }
}
