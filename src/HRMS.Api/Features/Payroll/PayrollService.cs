using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Scheduling;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Payroll;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Payroll;

/// <summary>
/// Salary structures, payroll settings, payroll runs and payslips. salary.manage covers HR/finance work; payroll.approve (SuperAdmin and AdminHR)
/// approves runs (never the submitter); salary.read.own reads one's own structure and approved payslips. Salary values are never logged.
/// </summary>
public sealed partial class PayrollService(SqlConnectionFactory connections, IOptions<AuthOptions> authentication, TimeProvider clock, SchedulingService scheduling)
{
    private const decimal MaximumMoney = 1_000_000_000m;
    private Guid Org => authentication.Value.OrganizationId;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 30, cancellationToken: ct);
    private static bool Can(MeResponse me, string code) => me.Permissions.Contains(code, StringComparer.Ordinal);
    private static void Require(MeResponse me, params string[] codes) { if (!codes.Any(code => Can(me, code))) throw Forbidden("You do not have permission for this payroll action."); }
    private static PeopleFailure Forbidden(string message) => new("forbidden", 403, message);
    private static DateTime Date(string? text) => DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 1900 and <= 9998 ? date : throw PeopleFailure.Invalid();
    private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? value) => value is { } some ? Utc(some) : null;
    private static string Text(string? value, int max, bool required = true)
    {
        var text = value?.Trim() ?? "";
        if ((required && text.Length == 0) || text.Length > max || text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'))) throw PeopleFailure.Invalid();
        return text;
    }
    private static decimal Amount(decimal value) => value is >= 0 and <= MaximumMoney && decimal.Round(value, 2) == value ? value : throw PeopleFailure.Invalid();
    private static byte[] Version(string? value)
    {
        var bytes = new byte[8];
        if (value is null || value.Length != 12 || !Convert.TryFromBase64String(value, bytes, out var count) || count != 8) throw PeopleFailure.Invalid();
        return bytes;
    }
    private async Task<DateTime> TodayAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct) => LocalDate(Now, await ZoneAsync(c, tx, ct));
    private async Task<TimeZoneInfo> ZoneAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct)
    {
        var zone = await c.QuerySingleAsync<string>(Cmd("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org }, tx, ct));
        try { return TimeZoneInfo.FindSystemTimeZoneById(zone); }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { throw PeopleFailure.Conflict("The organization timezone needs review."); }
    }
    private static DateTime LocalDate(DateTime utc, TimeZoneInfo zone) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone).Date;

    // ---- Salary structures ----

    public async Task<SalaryEmployeeItem[]> SalaryEmployeesAsync(MeResponse me, CancellationToken ct)
    {
        Require(me, "salary.manage");
        await using var c = await connections.OpenAsync(ct);
        var employees = (await c.QueryAsync<EmployeeRow>(Cmd("SELECT Id,EmployeeCode,FirstName+' '+LastName FullName,Status,JoiningDate,LeavingDate FROM people.Employees WHERE OrganizationId=@Org ORDER BY EmployeeCode;", new { Org }, null, ct))).ToArray();
        var today = await TodayAsync(c, null, ct);
        var structures = await StructuresAsync(c, null, null, today, ct);
        return employees.Select(row => new SalaryEmployeeItem(row.Id, row.EmployeeCode, row.FullName, row.Status,
            structures.Where(item => item.EmployeeId == row.Id).OrderByDescending(item => item.EffectiveFrom, StringComparer.Ordinal).FirstOrDefault())).ToArray();
    }

    public async Task<SalaryStructureItem[]> EmployeeStructuresAsync(MeResponse me, Guid employee, CancellationToken ct)
    {
        if (!Can(me, "salary.manage") && !(Can(me, "salary.read.own") && me.EmployeeId == employee)) throw PeopleFailure.Missing();
        await using var c = await connections.OpenAsync(ct);
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Org, Employee = employee }, null, ct)) == 0) throw PeopleFailure.Missing();
        return (await StructuresAsync(c, null, employee, null, ct)).OrderByDescending(item => item.EffectiveFrom, StringComparer.Ordinal).ToArray();
    }

    public async Task<SalaryStructureItem> CreateStructureAsync(MeResponse me, Guid employee, SalaryStructureInput input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        if (me.EmployeeId == employee) throw Forbidden("You cannot change your own salary.");
        var from = Date(input.EffectiveFrom);
        if (input.TaxStatus is not ("Single" or "Married")) throw PeopleFailure.Invalid();
        var allowances = Components(input.Allowances); var deductions = Components(input.Deductions);
        var basic = Amount(input.BasicMonthly); var cit = Amount(input.CitMonthly ?? 0m);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var person = await c.QuerySingleOrDefaultAsync<EmployeeRow>(Cmd("SELECT Id,EmployeeCode,FirstName+' '+LastName FullName,Status,JoiningDate,LeavingDate FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Org, Employee = employee }, tx, ct)) ?? throw PeopleFailure.Missing();
        if (from < person.JoiningDate) throw PeopleFailure.Conflict("A salary cannot start before the employee's joining date.");
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM payroll.SalaryStructures WHERE OrganizationId=@Org AND EmployeeId=@Employee AND EffectiveFrom=@From;", new { Org, Employee = employee, From = from }, tx, ct)) > 0)
            throw PeopleFailure.Conflict("A salary revision already starts on this date. Choose another effective date.");
        var id = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("INSERT payroll.SalaryStructures(Id,OrganizationId,EmployeeId,EffectiveFrom,BasicMonthly,SsfEnrolled,CitMonthly,TaxStatus,CreatedByUserId,CreatedAtUtc) VALUES(@Id,@Org,@Employee,@From,@Basic,@Ssf,@Cit,@Status,@User,@Now);",
            new { Id = id, Org, Employee = employee, From = from, Basic = basic, Ssf = input.SsfEnrolled, Cit = cit, Status = input.TaxStatus, User = me.Id, Now }, tx, ct));
        var order = 0;
        foreach (var (kind, items) in new[] { ("Allowance", allowances), ("Deduction", deductions) })
            foreach (var item in items)
                await c.ExecuteAsync(Cmd("INSERT payroll.SalaryComponents(Id,OrganizationId,StructureId,Kind,Name,Amount,SortOrder) VALUES(NEWID(),@Org,@Structure,@Kind,@Name,@Amount,@Order);",
                    new { Org, Structure = id, Kind = kind, item.Name, item.Amount, Order = ++order }, tx, ct));
        var result = (await StructuresAsync(c, tx, employee, null, ct)).Single(item => item.Id == id);
        await tx.CommitAsync(ct); return result;
    }

    private static SalaryComponentInput[] Components(SalaryComponentInput[]? items)
    {
        items ??= [];
        if (items.Length > 20) throw PeopleFailure.Invalid();
        return items.Select(item => new SalaryComponentInput(Text(item.Name, 100), Amount(item.Amount))).ToArray();
    }

    /// <summary>Structures for one employee (or all), optionally only those effective on a date.</summary>
    private async Task<SalaryStructureItem[]> StructuresAsync(SqlConnection c, DbTransaction? tx, Guid? employee, DateTime? effectiveOn, CancellationToken ct)
    {
        var rows = (await c.QueryAsync<StructureRow>(Cmd("SELECT Id,EmployeeId,EffectiveFrom,BasicMonthly,SsfEnrolled,CitMonthly,TaxStatus,CreatedAtUtc FROM payroll.SalaryStructures WHERE OrganizationId=@Org AND (@Employee IS NULL OR EmployeeId=@Employee) AND (@On IS NULL OR EffectiveFrom<=@On);", new { Org, Employee = employee, On = effectiveOn }, tx, ct))).ToArray();
        var components = (await c.QueryAsync<ComponentRow>(Cmd("SELECT c.StructureId,c.Kind,c.Name,c.Amount FROM payroll.SalaryComponents c JOIN payroll.SalaryStructures s ON s.OrganizationId=c.OrganizationId AND s.Id=c.StructureId WHERE c.OrganizationId=@Org AND (@Employee IS NULL OR s.EmployeeId=@Employee) AND (@On IS NULL OR s.EffectiveFrom<=@On) ORDER BY c.SortOrder;", new { Org, Employee = employee, On = effectiveOn }, tx, ct))).ToLookup(row => row.StructureId);
        return rows.Select(row => new SalaryStructureItem(row.Id, row.EmployeeId, Day(row.EffectiveFrom), row.BasicMonthly, row.SsfEnrolled, row.CitMonthly, row.TaxStatus,
            components[row.Id].Where(item => item.Kind == "Allowance").Select(item => new SalaryComponentInput(item.Name, item.Amount)).ToArray(),
            components[row.Id].Where(item => item.Kind == "Deduction").Select(item => new SalaryComponentInput(item.Name, item.Amount)).ToArray(), Utc(row.CreatedAtUtc))).ToArray();
    }

    // ---- Settings: SSF rates and tax slabs by fiscal year ----

    public async Task<PayrollSettingsItem> SettingsAsync(MeResponse me, int fiscalYear, CancellationToken ct)
    {
        Require(me, "salary.manage");
        if (fiscalYear is < 2000 or > 2200) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct);
        return await LoadSettingsAsync(c, null, fiscalYear, ct);
    }

    public async Task<PayrollSettingsItem> SaveSettingsAsync(MeResponse me, int fiscalYear, PayrollSettingsInput input, CancellationToken ct)
    {
        Require(me, "salary.manage");
        if (fiscalYear is < 2000 or > 2200 || input.SsfEmployeeRate is < 0 or > 1 || input.SsfEmployerRate is < 0 or > 1 ||
            input.RetirementDeductionCap is < 0 or > MaximumMoney || (input.SingleSlabs?.Length ?? 0) > 20 || (input.MarriedSlabs?.Length ?? 0) > 20) throw PeopleFailure.Invalid();
        var single = (input.SingleSlabs ?? []).Select(slab => new TaxSlab(slab.UpperLimit, slab.Rate)).ToArray();
        var married = (input.MarriedSlabs ?? []).Select(slab => new TaxSlab(slab.UpperLimit, slab.Rate)).ToArray();
        try { PayrollCalculator.ValidateSlabs(single); PayrollCalculator.ValidateSlabs(married); }
        catch (ArgumentException) { throw PeopleFailure.Invalid(); }
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(Cmd("""
            UPDATE payroll.FiscalYearSettings WITH(UPDLOCK,HOLDLOCK) SET SsfEmployeeRate=@Employee,SsfEmployerRate=@Employer,SsfExemptsFirstSlab=@Exempt,RetirementDeductionCap=@Cap,UpdatedByUserId=@User,UpdatedAtUtc=@Now
            WHERE OrganizationId=@Org AND FiscalYear=@Year;
            IF @@ROWCOUNT=0 INSERT payroll.FiscalYearSettings(OrganizationId,FiscalYear,SsfEmployeeRate,SsfEmployerRate,SsfExemptsFirstSlab,RetirementDeductionCap,UpdatedByUserId,UpdatedAtUtc)
            VALUES(@Org,@Year,@Employee,@Employer,@Exempt,@Cap,@User,@Now);
            DELETE payroll.TaxSlabs WHERE OrganizationId=@Org AND FiscalYear=@Year;
            """, new { Org, Year = fiscalYear, Employee = input.SsfEmployeeRate, Employer = input.SsfEmployerRate, Exempt = input.SsfExemptsFirstSlab, Cap = input.RetirementDeductionCap, User = me.Id, Now }, tx, ct));
        foreach (var (status, slabs) in new[] { ("Single", single), ("Married", married) })
            for (var index = 0; index < slabs.Length; index++)
                await c.ExecuteAsync(Cmd("INSERT payroll.TaxSlabs(Id,OrganizationId,FiscalYear,TaxStatus,SortOrder,UpperLimit,Rate) VALUES(NEWID(),@Org,@Year,@Status,@Order,@Upper,@Rate);",
                    new { Org, Year = fiscalYear, Status = status, Order = index + 1, Upper = slabs[index].UpperLimit, slabs[index].Rate }, tx, ct));
        var result = await LoadSettingsAsync(c, tx, fiscalYear, ct);
        await tx.CommitAsync(ct); return result;
    }

    private async Task<PayrollSettingsItem> LoadSettingsAsync(SqlConnection c, DbTransaction? tx, int fiscalYear, CancellationToken ct)
    {
        var row = await c.QuerySingleOrDefaultAsync<SettingsRow>(Cmd("SELECT TOP(1) FiscalYear,SsfEmployeeRate,SsfEmployerRate,SsfExemptsFirstSlab,RetirementDeductionCap FROM payroll.FiscalYearSettings WHERE OrganizationId=@Org AND FiscalYear<=@Year ORDER BY FiscalYear DESC;", new { Org, Year = fiscalYear }, tx, ct));
        var slabs = (await c.QueryAsync<SlabRow>(Cmd("SELECT TaxStatus,UpperLimit,Rate FROM payroll.TaxSlabs WHERE OrganizationId=@Org AND FiscalYear=@Year ORDER BY TaxStatus,SortOrder;", new { Org, Year = fiscalYear }, tx, ct))).ToArray();
        TaxSlabInput[] For(string status) => slabs.Where(slab => slab.TaxStatus == status).Select(slab => new TaxSlabInput(slab.UpperLimit, slab.Rate)).ToArray();
        return new(fiscalYear, NepalFiscalYear.Label(fiscalYear), row?.FiscalYear, row?.SsfEmployeeRate ?? 0m, row?.SsfEmployerRate ?? 0m, row?.SsfExemptsFirstSlab ?? true, row?.RetirementDeductionCap, For("Single"), For("Married"));
    }

    private sealed class EmployeeRow { public Guid Id { get; set; } public string EmployeeCode { get; set; } = ""; public string FullName { get; set; } = ""; public string Status { get; set; } = ""; public DateTime JoiningDate { get; set; } public DateTime? LeavingDate { get; set; } }
    private sealed class StructureRow { public Guid Id { get; set; } public Guid EmployeeId { get; set; } public DateTime EffectiveFrom { get; set; } public decimal BasicMonthly { get; set; } public bool SsfEnrolled { get; set; } public decimal CitMonthly { get; set; } public string TaxStatus { get; set; } = ""; public DateTime CreatedAtUtc { get; set; } }
    private sealed class ComponentRow { public Guid StructureId { get; set; } public string Kind { get; set; } = ""; public string Name { get; set; } = ""; public decimal Amount { get; set; } }
    private sealed class SettingsRow { public int FiscalYear { get; set; } public decimal SsfEmployeeRate { get; set; } public decimal SsfEmployerRate { get; set; } public bool SsfExemptsFirstSlab { get; set; } public decimal? RetirementDeductionCap { get; set; } }
    private sealed class SlabRow { public string TaxStatus { get; set; } = ""; public decimal? UpperLimit { get; set; } public decimal Rate { get; set; } }
}
