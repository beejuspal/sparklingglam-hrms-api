using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Scheduling;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Leave;
using HRMS.Infrastructure.LeaveNotifications;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Leave;

public sealed partial class SimpleLeaveService(SqlConnectionFactory connections, IOptions<AuthOptions> authentication, TimeProvider clock,
    SchedulingService scheduling, LeaveNotificationOutbox notifications)
{
    private Guid Org => authentication.Value.OrganizationId;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 15, cancellationToken: ct);
    private static bool Can(MeResponse me, string code) => me.Permissions.Contains(code, StringComparer.Ordinal);
    private static bool GlobalRead(MeResponse me) => Can(me, "leave.read.all") || Can(me, "leave.request.manage");
    private static bool OwnRead(MeResponse me) => Can(me, "leave.read.own") || Can(me, "leave.request.create");
    private static Guid Own(MeResponse me) => me.EmployeeId ?? throw new PeopleFailure("employee_required", 403, "A linked employee profile is required.");
    private static void Require(MeResponse me, string code) { if (!Can(me, code)) throw new PeopleFailure("forbidden", 403, "You do not have permission for this leave action."); }
    private static DateTime Date(string? text) => DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 1900 and <= 9998 ? date : throw PeopleFailure.Invalid();
    private static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Text(string? value, bool required = true, int max = 2000)
    {
        var text = value?.Trim() ?? "";
        if ((required && text.Length == 0) || text.Length > max || text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t'))) throw PeopleFailure.Invalid();
        return text;
    }
    private static byte[] Version(string? value)
    {
        var bytes = new byte[8];
        if (value is null || value.Length != 12 || !Convert.TryFromBase64String(value, bytes, out var count) || count != 8) throw PeopleFailure.Invalid();
        return bytes;
    }
    private static void Check(byte[] actual, string? expected) { if (!actual.AsSpan().SequenceEqual(Version(expected))) throw PeopleFailure.Stale(); }
    private async Task GateAsync(SqlConnection c, DbTransaction tx, CancellationToken ct) => await SchedulingGate.LockReadAsync(c, tx, Org, ct);
    /// <summary>Lock the request's employee before reading the row, so status checks and the update see the same state.</summary>
    private async Task LockRequestOwnerAsync(SqlConnection c, DbTransaction tx, Guid request, CancellationToken ct)
    {
        var owner = await c.ExecuteScalarAsync<Guid?>(Cmd("SELECT EmployeeId FROM [leave].SimpleRequests WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = request }, tx, ct)) ?? throw PeopleFailure.Missing();
        await LeaveGate.LockEmployeeAsync(c, tx, Org, owner, ct);
    }
    private async Task<DateTime> TodayAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct)
    {
        var zone = await c.QuerySingleAsync<string>(Cmd("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org }, tx, ct));
        try { return TimeZoneInfo.ConvertTimeFromUtc(Now, TimeZoneInfo.FindSystemTimeZoneById(zone)).Date; }
        catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { throw PeopleFailure.Conflict("The organization timezone needs review."); }
    }
    private Task<EmployeeState?> EmployeeAsync(SqlConnection c, DbTransaction? tx, Guid employee, CancellationToken ct) => c.QuerySingleOrDefaultAsync<EmployeeState>(Cmd("SELECT Id,UserId,JoiningDate,LeavingDate,Status FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Org, Employee = employee }, tx, ct));
    private Task<int> TeamAsync(SqlConnection c, DbTransaction? tx, Guid employee, Guid? manager, DateTime today, CancellationToken ct) => c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org AND EmployeeId=@Employee AND ManagerEmployeeId=@Manager AND EffectiveFrom<=@Today AND (EffectiveTo IS NULL OR EffectiveTo>@Today);", new { Org, Employee = employee, Manager = manager, Today = today }, tx, ct));
    private async Task RequireReadAsync(SqlConnection c, DbTransaction? tx, MeResponse me, Guid employee, CancellationToken ct)
    {
        if (GlobalRead(me) || (me.EmployeeId == employee && OwnRead(me))) return;
        if (Can(me, "leave.read.team") && me.EmployeeId.HasValue && await TeamAsync(c, tx, employee, me.EmployeeId, await TodayAsync(c, tx, ct), ct) > 0) return;
        throw PeopleFailure.Missing();
    }
    private async Task<bool> PrivateAsync(SqlConnection c, DbTransaction? tx, MeResponse me, Guid employee, CancellationToken ct) => GlobalRead(me) ||
        (me.EmployeeId == employee && OwnRead(me)) || (Can(me, "leave.request.approve") && Can(me, "leave.read.team") && me.EmployeeId.HasValue && await TeamAsync(c, tx, employee, me.EmployeeId, await TodayAsync(c, tx, ct), ct) > 0);
    private async Task RequireReviewAsync(SqlConnection c, DbTransaction tx, MeResponse me, Guid employee, CancellationToken ct)
    {
        Require(me, "leave.request.approve");
        var profile = await EmployeeAsync(c, tx, employee, ct) ?? throw PeopleFailure.Missing();
        if (me.EmployeeId == employee || me.Id == profile.UserId) throw new PeopleFailure("forbidden", 403, "Self-approval is forbidden.");
        if (GlobalRead(me)) return;
        if (Can(me, "leave.read.team") && me.EmployeeId.HasValue && await TeamAsync(c, tx, employee, me.EmployeeId, await TodayAsync(c, tx, ct), ct) > 0) return;
        throw new PeopleFailure("forbidden", 403, "Only an authorized current team manager or HR reviewer can decide this request.");
    }
    private Task HistoryAsync(SqlConnection c, DbTransaction tx, Guid request, Guid actor, string action, string? remarks, CancellationToken ct) => c.ExecuteAsync(Cmd("INSERT [leave].SimpleHistory(Id,OrganizationId,RequestId,ActorUserId,Action,Remarks,CreatedAtUtc) VALUES(NEWID(),@Org,@Request,@Actor,@Action,@Remarks,@Now);", new { Org, Request = request, Actor = actor, Action = action, Remarks = remarks, Now }, tx, ct));
    private sealed class EmployeeState { public Guid Id { get; set; } public Guid? UserId { get; set; } public DateTime JoiningDate { get; set; } public DateTime? LeavingDate { get; set; } public string Status { get; set; } = ""; }
}
