using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Scheduling;

public sealed partial class SchedulingService
{
    private const string HolidayColumns = "Id,Name,[Date],Description,Type,IsPaid,IsActive,Recurrence,DepartmentId,WorkLocationId,Version";
    private const string SpecialColumns = "Id,[Date],EmployeeId,IsPaid,Reason,IsActive,Version";
    private const string PeriodColumns = "Id,Kind,Name,FromDate,ToDate,Version";

    public async Task<HolidayItem[]> HolidaysAsync(MeResponse me, CancellationToken ct)
    {
        RequireRead(me); await using var c = await connections.OpenAsync(ct);
        return (await c.QueryAsync<HolidayRow>(Cmd($"SELECT {HolidayColumns} FROM scheduling.Holidays WHERE OrganizationId=@Org ORDER BY [Date],Name,Id;", new { Org }, null, ct))).Select(row => row.Item()).ToArray();
    }
    public async Task<PeriodItem[]> PeriodsAsync(MeResponse me, CancellationToken ct)
    {
        RequireRead(me); await using var c = await connections.OpenAsync(ct);
        return (await c.QueryAsync<PeriodRow>(Cmd($"SELECT {PeriodColumns} FROM scheduling.YearPeriods WHERE OrganizationId=@Org ORDER BY FromDate DESC,Kind,Id;", new { Org }, null, ct))).Select(row => row.Item()).ToArray();
    }
    public async Task<SpecialDayItem[]> SpecialDaysAsync(MeResponse me, CancellationToken ct)
    {
        RequireRead(me); await using var c = await connections.OpenAsync(ct);
        var all = Can(me, "scheduling.manage") || Can(me, "holiday.manage");
        return (await c.QueryAsync<SpecialRow>(Cmd($"SELECT {SpecialColumns} FROM scheduling.SpecialWorkingDays WHERE OrganizationId=@Org AND (@All=1 OR EmployeeId IS NULL OR EmployeeId=@Employee) ORDER BY [Date],Id;", new { Org, All = all, Employee = me.EmployeeId }, null, ct))).Select(row => row.Item()).ToArray();
    }

    public async Task<HolidayItem> SaveHolidayAsync(MeResponse me, Guid? id, HolidayInput input, CancellationToken ct)
    {
        RequireHolidayManage(me); var name = Text(input.Name, 150); var date = Date(input.Date); var description = Text(input.Description, 2000, false);
        if (input.Type is not ("Mandatory" or "Optional") || input.Recurrence is not ("None" or "AnnualGregorian" or "AnnualBikramSambat")) throw PeopleFailure.Invalid();
        if (input.Recurrence == "AnnualBikramSambat")
        {
            try { _ = BikramSambatCalendar.FromGregorian(DateOnly.FromDateTime(date)); }
            catch (ArgumentException) { throw PeopleFailure.Conflict("The holiday date is outside the supported Bikram Sambat calendar range."); }
        }
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT (CASE WHEN @Department IS NULL OR EXISTS(SELECT 1 FROM people.Departments WHERE OrganizationId=@Org AND Id=@Department) THEN 1 ELSE 0 END)+(CASE WHEN @Location IS NULL OR EXISTS(SELECT 1 FROM people.WorkLocations WHERE OrganizationId=@Org AND Id=@Location) THEN 1 ELSE 0 END);", new { Org, Department = input.DepartmentId, Location = input.WorkLocationId }, tx, ct)) != 2) throw PeopleFailure.Missing();
        HolidayRow? before = null; var entity = id ?? Guid.NewGuid();
        if (id.HasValue)
        {
            before = await HolidayAsync(c, tx, entity, ct); Check(before.Version, input.Version);
        }
        var args = new { Org, Id = entity, Name = name, Date = date, Description = description, input.Type, input.IsPaid, input.IsActive, input.Recurrence, input.DepartmentId, input.WorkLocationId, Now };
        await c.ExecuteAsync(Cmd(id.HasValue ? "UPDATE scheduling.Holidays SET Name=@Name,[Date]=@Date,Description=@Description,Type=@Type,IsPaid=@IsPaid,IsActive=@IsActive,Recurrence=@Recurrence,DepartmentId=@DepartmentId,WorkLocationId=@WorkLocationId,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;" : "INSERT scheduling.Holidays(Id,OrganizationId,Name,[Date],Description,Type,IsPaid,IsActive,Recurrence,DepartmentId,WorkLocationId) VALUES(@Id,@Org,@Name,@Date,@Description,@Type,@IsPaid,@IsActive,@Recurrence,@DepartmentId,@WorkLocationId);", args, tx, ct));
        var result = (await HolidayAsync(c, tx, entity, ct)).Item(); await AuditAsync(c, tx, me.Id, entity, id.HasValue ? "holiday.updated" : "holiday.created", before?.Item(), result, ct); await tx.CommitAsync(ct); return result;
    }

    public async Task<SpecialDayItem> SaveSpecialDayAsync(MeResponse me, Guid? id, SpecialDayInput input, CancellationToken ct)
    {
        RequireManage(me); var date = Date(input.Date); var reason = Text(input.Reason, 2000);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        if (input.EmployeeId is { } employee) _ = await EmployeeAsync(c, tx, employee, ct);
        SpecialRow? before = null; var entity = id ?? Guid.NewGuid();
        if (id.HasValue)
        {
            before = await c.QuerySingleOrDefaultAsync<SpecialRow>(Cmd($"SELECT {SpecialColumns} FROM scheduling.SpecialWorkingDays WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = entity }, tx, ct)) ?? throw PeopleFailure.Missing();
            Check(before.Version, input.Version);
        }
        var args = new { Org, Id = entity, Date = date, input.EmployeeId, input.IsPaid, Reason = reason, input.IsActive, Now };
        await c.ExecuteAsync(Cmd(id.HasValue ? "UPDATE scheduling.SpecialWorkingDays SET [Date]=@Date,EmployeeId=@EmployeeId,IsPaid=@IsPaid,Reason=@Reason,IsActive=@IsActive,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;" : "INSERT scheduling.SpecialWorkingDays(Id,OrganizationId,[Date],EmployeeId,IsPaid,Reason,IsActive) VALUES(@Id,@Org,@Date,@EmployeeId,@IsPaid,@Reason,@IsActive);", args, tx, ct));
        var row = await c.QuerySingleAsync<SpecialRow>(Cmd($"SELECT {SpecialColumns} FROM scheduling.SpecialWorkingDays WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = entity }, tx, ct));
        var result = row.Item(); await AuditAsync(c, tx, me.Id, entity, id.HasValue ? "special-day.updated" : "special-day.created", before?.Item(), result, ct); await tx.CommitAsync(ct); return result;
    }

    public async Task<PeriodItem> SavePeriodAsync(MeResponse me, Guid? id, PeriodInput input, CancellationToken ct)
    {
        RequireManage(me); var name = Text(input.Name, 150); var from = Date(input.From); var to = Date(input.To);
        if (input.Kind is not ("Fiscal" or "Leave") || to <= from) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await SchedulingGate.LockAsync(c, tx, Org, ct);
        PeriodRow? before = null; var entity = id ?? Guid.NewGuid();
        if (id.HasValue)
        {
            before = await PeriodAsync(c, tx, entity, ct); Check(before.Version, input.Version);
            if (before.Kind != input.Kind) throw PeopleFailure.Conflict("A period's kind is stable; create a separate period for a different purpose.");
            if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM scheduling.OptionalHolidaySelections WHERE OrganizationId=@Org AND PeriodId=@Id AND Status='Selected' AND ([Date]<@From OR [Date]>=@To);", new { Org, Id = entity, From = from, To = to }, tx, ct)) != 0) throw PeopleFailure.Conflict("The period must continue to contain its selected optional holidays.");
        }
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM scheduling.YearPeriods WHERE OrganizationId=@Org AND Kind=@Kind AND Id<>@Id AND FromDate<@To AND ToDate>@From;", new { Org, input.Kind, Id = entity, From = from, To = to }, tx, ct)) != 0) throw PeopleFailure.Conflict("Periods of the same kind cannot overlap.");
        var args = new { Org, Id = entity, input.Kind, Name = name, From = from, To = to, Now };
        await c.ExecuteAsync(Cmd(id.HasValue ? "UPDATE scheduling.YearPeriods SET Name=@Name,FromDate=@From,ToDate=@To,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;" : "INSERT scheduling.YearPeriods(Id,OrganizationId,Kind,Name,FromDate,ToDate) VALUES(@Id,@Org,@Kind,@Name,@From,@To);", args, tx, ct));
        var result = (await PeriodAsync(c, tx, entity, ct)).Item(); await AuditAsync(c, tx, me.Id, entity, id.HasValue ? "period.updated" : "period.created", before?.Item(), result, ct); await tx.CommitAsync(ct); return result;
    }

    private async Task<HolidayRow> HolidayAsync(SqlConnection c, DbTransaction tx, Guid id, CancellationToken ct) => await c.QuerySingleOrDefaultAsync<HolidayRow>(Cmd($"SELECT {HolidayColumns} FROM scheduling.Holidays WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
    private async Task<PeriodRow> PeriodAsync(SqlConnection c, DbTransaction tx, Guid id, CancellationToken ct) => await c.QuerySingleOrDefaultAsync<PeriodRow>(Cmd($"SELECT {PeriodColumns} FROM scheduling.YearPeriods WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();

    internal sealed class HolidayRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = ""; public DateTime Date { get; set; }
        public string Description { get; set; } = ""; public string Type { get; set; } = "";
        public bool IsPaid { get; set; }
        public bool IsActive { get; set; }
        public string Recurrence { get; set; } = ""; public Guid? DepartmentId { get; set; }
        public Guid? WorkLocationId { get; set; }
        public byte[] Version { get; set; } = [];
        public HolidayItem Item() => new(Id, Name, Day(Date), Description, Type, IsPaid, IsActive, Recurrence, DepartmentId, WorkLocationId, SchedulingService.Version(Version));
    }
    internal sealed class SpecialRow
    {
        public Guid Id { get; set; }
        public DateTime Date { get; set; }
        public Guid? EmployeeId { get; set; }
        public bool IsPaid { get; set; }
        public string Reason { get; set; } = ""; public bool IsActive { get; set; }
        public byte[] Version { get; set; } = [];
        public SpecialDayItem Item() => new(Id, Day(Date), EmployeeId, IsPaid, Reason, IsActive, SchedulingService.Version(Version));
    }
    internal sealed class PeriodRow
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = ""; public string Name { get; set; } = ""; public DateTime FromDate { get; set; }
        public DateTime ToDate { get; set; }
        public byte[] Version { get; set; } = [];
        public PeriodItem Item() => new(Id, Kind, Name, Day(FromDate), Day(ToDate), SchedulingService.Version(Version));
    }
}
