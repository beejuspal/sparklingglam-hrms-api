using System.Data.Common;
using System.Globalization;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.People;

public sealed partial class PeopleService(SqlConnectionFactory connections, IOptions<AuthOptions> options, TimeProvider clock)
{
    private Guid Org => options.Value.OrganizationId;
    // Preserve bounded Unicode contact fields in storage; this JSON is never emitted as HTML.
    private static readonly global::System.Text.Json.JsonSerializerOptions ContactJson = new() { Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string EmployeeColumns = "Id,UserId,EmployeeCode,FirstName,LastName,WorkEmail,Phone,JoiningDate,LeavingDate,Status,Version,EmergencyContactJson,PhotoFileObjectId,PanNumber,SsfNumber,BankName,BankAccountName,BankAccountNumber";
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 15, cancellationToken: ct);
    private static string Table(string kind) => kind switch { "departments" => "people.Departments", "designations" => "people.Designations", "locations" => "people.WorkLocations", _ => throw PeopleFailure.Missing() };
    private static string LookupColumns(string kind) => "Id,Code,Name,IsActive,Version," + (kind == "departments" ? "ParentDepartmentId" : "CAST(NULL AS uniqueidentifier) ParentDepartmentId") + "," + (kind == "locations" ? "Address" : "CAST(NULL AS nvarchar(500)) Address");
    internal static bool Text(string? text, int max, bool required = true) => text is not null && text.Length <= max && (!required || !string.IsNullOrWhiteSpace(text)) && !text.Any(char.IsControl);
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static bool Digits(string? value, int min, int max) => string.IsNullOrWhiteSpace(value) || (value.Trim().Length >= min && value.Trim().Length <= max && value.Trim().All(char.IsAsciiDigit));
    private static bool Code(string? code) => Text(code, 40) && code!.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    internal static DateTime Date(string? value) => DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 1900 and <= 9998 ? date : throw PeopleFailure.Invalid();
    private static byte[] Version(string? value)
    {
        if (value is null || value.Length != 12) throw PeopleFailure.Invalid();
        try { var bytes = Convert.FromBase64String(value); return bytes.Length == 8 ? bytes : throw PeopleFailure.Invalid(); }
        catch (FormatException) { throw PeopleFailure.Invalid(); }
    }
    private async Task LockAsync(SqlConnection connection, DbTransaction tx, CancellationToken ct)
    {
        // Employment/department/location edits affect calendar applicability and leave eligibility.
        // Coordinate with clocking and leave before acquiring the existing people write gate.
        await SchedulingGate.LockAsync(connection, tx, Org, ct);
        // All people writes in an organization share this short lock: hierarchy/interval invariants span multiple rows.
        var result = await connection.ExecuteScalarAsync<int>(Cmd("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", new { Resource = $"people:{Org:N}" }, tx, ct));
        if (result < 0) throw PeopleFailure.Conflict("Another change is in progress. Try again.");
    }
    private Task AuditAsync(SqlConnection c, DbTransaction tx, Guid actor, Guid entity, string action, CancellationToken ct) => c.ExecuteAsync(Cmd("INSERT people.ChangeAuditLogs(Id,OrganizationId,ActorUserId,EntityId,Action) VALUES(NEWID(),@Org,@Actor,@Entity,@Action);", new { Org, Actor = actor, Entity = entity, Action = action }, tx, ct));
    private async Task<EmployeeRow> EmployeeAsync(SqlConnection c, Guid id, DbTransaction? tx, CancellationToken ct)
        => await c.QuerySingleOrDefaultAsync<EmployeeRow>(Cmd($"SELECT {EmployeeColumns} FROM people.Employees WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
    private static void CheckVersion(EmployeeRow row, string? version) { if (!row.Version.SequenceEqual(Version(version))) throw PeopleFailure.Stale(); }
    private static bool Can(MeResponse me, string permission) => me.Permissions.Contains(permission, StringComparer.Ordinal);
    private async Task<DateTime> TodayAsync(SqlConnection c, DbTransaction? tx, CancellationToken ct)
    {
        var zone = await c.QuerySingleAsync<string>(Cmd("SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org;", new { Org }, tx, ct));
        return TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(zone)).Date;
    }

    public async Task<LookupItem[]> LookupsAsync(string kind, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct);
        return (await c.QueryAsync<LookupRow>(Cmd($"SELECT {LookupColumns(kind)} FROM {Table(kind)} WHERE OrganizationId=@Org ORDER BY Name,Id;", new { Org }, null, ct))).Select(row => row.ToItem()).ToArray();
    }

    public async Task<LookupItem> SaveLookupAsync(string kind, Guid? id, LookupInput input, Guid actor, CancellationToken ct)
    {
        var table = Table(kind);
        if (!Code(input.Code) || !Text(input.Name, 150) || (input.Address is not null && !Text(input.Address, 500, false)) ||
            (kind != "departments" && input.ParentDepartmentId is not null) || (kind != "locations" && input.Address is not null)) throw PeopleFailure.Invalid();
        var expected = id.HasValue ? Version(input.Version) : null;
        await using var c = await connections.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        if (input.ParentDepartmentId is { } parent)
        {
            if (parent == id) throw PeopleFailure.Conflict("A department cannot report to itself.");
            var rows = (await c.QueryAsync<LookupRow>(Cmd($"SELECT {LookupColumns("departments")} FROM people.Departments WHERE OrganizationId=@Org;", new { Org }, tx, ct))).ToDictionary(row => row.Id);
            var visited = new HashSet<Guid>();
            var next = (Guid?)parent;
            while (next.HasValue)
            {
                if (next == id || !visited.Add(next.Value)) throw PeopleFailure.Conflict("The department hierarchy would contain a cycle.");
                if (!rows.TryGetValue(next.Value, out var row) || !row.IsActive) throw PeopleFailure.Invalid();
                next = row.ParentDepartmentId;
            }
        }
        var entity = id ?? Guid.NewGuid();
        var args = new { Org, Id = entity, Code = input.Code.Trim().ToUpperInvariant(), Name = input.Name.Trim(), input.IsActive, input.ParentDepartmentId, Address = input.Address?.Trim(), Version = expected };
        if (id.HasValue)
        {
            var exists = await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM {table} WHERE OrganizationId=@Org AND Id=@Id;", args, tx, ct));
            if (exists == 0) throw PeopleFailure.Missing();
            var extra = kind switch { "departments" => ",ParentDepartmentId=@ParentDepartmentId", "locations" => ",Address=@Address", _ => "" };
            if (await c.ExecuteAsync(Cmd($"UPDATE {table} SET Code=@Code,Name=@Name,IsActive=@IsActive,UpdatedAtUtc=SYSUTCDATETIME(){extra} WHERE OrganizationId=@Org AND Id=@Id AND Version=@Version;", args, tx, ct)) != 1) throw PeopleFailure.Stale();
        }
        else
        {
            var extraColumns = kind switch { "departments" => ",ParentDepartmentId", "locations" => ",Address", _ => "" };
            var extraValues = kind switch { "departments" => ",@ParentDepartmentId", "locations" => ",@Address", _ => "" };
            await c.ExecuteAsync(Cmd($"INSERT {table}(Id,OrganizationId,Code,Name,IsActive{extraColumns}) VALUES(@Id,@Org,@Code,@Name,@IsActive{extraValues});", args, tx, ct));
        }
        await AuditAsync(c, tx, actor, entity, $"{kind}.{(id.HasValue ? "updated" : "created")}", ct);
        var result = await c.QuerySingleAsync<LookupRow>(Cmd($"SELECT {LookupColumns(kind)} FROM {table} WHERE OrganizationId=@Org AND Id=@Id;", args, tx, ct));
        await tx.CommitAsync(ct);
        return result.ToItem();
    }

    private async Task<string> ScopeAsync(SqlConnection c, MeResponse me, string scope, DbTransaction? tx, CancellationToken ct)
    {
        if (scope == "all" && Can(me, "employees.read")) return "1=1";
        if (scope == "own" && (Can(me, "employees.read.own") || Can(me, "employees.read"))) return "e.Id=@Self";
        if (scope == "team" && (Can(me, "employees.read.team") || Can(me, "employees.read")))
        {
            _ = await TodayAsync(c, tx, ct);
            return "EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments m WHERE m.OrganizationId=e.OrganizationId AND m.EmployeeId=e.Id AND m.ManagerEmployeeId=@Self AND m.EffectiveFrom<=@Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo>@Today))";
        }
        throw new PeopleFailure("forbidden", 403, "You do not have permission for this scope.");
    }

    public async Task<EmployeePage> EmployeesAsync(MeResponse me, string scope, string? search, string? status, Guid? department, int page, int size, CancellationToken ct)
    {
        if (page < 1 || page > 100000 || size is < 1 or > 100 || (search?.Length ?? 0) > 100 || (status is not null && status is not ("Active" or "Inactive" or "Resigned"))) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct);
        var predicate = await ScopeAsync(c, me, scope, null, ct);
        var today = await TodayAsync(c, null, ct);
        var escaped = (search ?? "").Replace("~", "~~", StringComparison.Ordinal).Replace("%", "~%", StringComparison.Ordinal).Replace("_", "~_", StringComparison.Ordinal).Replace("[", "~[", StringComparison.Ordinal);
        var where = $"e.OrganizationId=@Org AND ({predicate}) AND (@Status IS NULL OR e.Status=@Status) AND (@Search='' OR e.EmployeeCode LIKE @Pattern ESCAPE '~' OR e.FirstName LIKE @Pattern ESCAPE '~' OR e.LastName LIKE @Pattern ESCAPE '~' OR e.WorkEmail LIKE @Pattern ESCAPE '~') AND (@Department IS NULL OR EXISTS(SELECT 1 FROM people.EmployeeEmploymentHistory h WHERE h.OrganizationId=e.OrganizationId AND h.EmployeeId=e.Id AND h.DepartmentId=@Department AND h.EffectiveFrom<=@Today AND (h.EffectiveTo IS NULL OR h.EffectiveTo>@Today)))";
        var args = new { Org, Self = me.EmployeeId, Today = today, Search = search ?? "", Pattern = $"%{escaped}%", Status = status, Department = department, Skip = (page - 1) * size, Size = size };
        // One snapshot avoids a count/page mismatch during concurrent onboarding.
        await using var tx = await c.BeginTransactionAsync(global::System.Data.IsolationLevel.Serializable, ct);
        var total = await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM people.Employees e WHERE {where};", args, tx, ct));
        var rows = await c.QueryAsync<EmployeeRow>(Cmd($"SELECT {string.Join(',', EmployeeColumns.Split(',').Select(column => "e." + column))} FROM people.Employees e WHERE {where} ORDER BY e.EmployeeCode,e.Id OFFSET @Skip ROWS FETCH NEXT @Size ROWS ONLY;", args, tx, ct));
        var deactivated = await DeactivatedAsync(c, me, tx, ct);
        await tx.CommitAsync(ct);
        return new(rows.Select(row => row.ToItem(Can(me, "employees.read") || row.Id == me.EmployeeId) with { SignInDeactivated = deactivated.Contains(row.Id) }).ToArray(), total, page, size);
    }

    public async Task<EmployeeItem> GetEmployeeAsync(MeResponse me, Guid id, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct);
        var row = await EmployeeAsync(c, id, null, ct);
        if (!Can(me, "employees.read") && !(Can(me, "employees.read.own") && me.EmployeeId == id))
        {
            if (!Can(me, "employees.read.team") || me.EmployeeId is null) throw PeopleFailure.Missing();
            var today = await TodayAsync(c, null, ct);
            if (!await c.ExecuteScalarAsync<bool>(Cmd("SELECT CONVERT(bit,CASE WHEN EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments WHERE OrganizationId=@Org AND EmployeeId=@Id AND ManagerEmployeeId=@Self AND EffectiveFrom<=@Today AND (EffectiveTo IS NULL OR EffectiveTo>@Today)) THEN 1 ELSE 0 END);", new { Org, Id = id, Self = me.EmployeeId, Today = today }, null, ct))) throw PeopleFailure.Missing();
        }
        var deactivated = await DeactivatedAsync(c, me, null, ct);
        return row.ToItem(Can(me, "employees.read") || me.EmployeeId == id) with { SignInDeactivated = deactivated.Contains(id) };
    }

    /// <summary>Employees whose account a SuperAdmin deactivated (Blocked). Shown only to people who read every employee.</summary>
    private async Task<HashSet<Guid>> DeactivatedAsync(SqlConnection c, MeResponse me, DbTransaction? tx, CancellationToken ct)
        => Can(me, "employees.read")
            ? (await c.QueryAsync<Guid>(Cmd("SELECT EmployeeId FROM auth.Users WHERE OrganizationId=@Org AND Status='Blocked' AND EmployeeId IS NOT NULL;", new { Org }, tx, ct))).ToHashSet()
            : [];

    public async Task<EmployeeItem> SaveEmployeeAsync(Guid? id, EmployeeInput input, Guid actor, CancellationToken ct)
    {
        var email = AuthService.NormalizeEmail(input.WorkEmail);
        if (!Code(input.EmployeeCode) || !Text(input.FirstName, 100) || !Text(input.LastName, 100) || email is null || (input.Phone is not null && !Text(input.Phone, 40, false)) || input.Status is not ("Active" or "Inactive" or "Resigned")) throw PeopleFailure.Invalid();
        if (input.FirstName.Trim().Length + input.LastName.Trim().Length + 1 > 200) throw PeopleFailure.Invalid();
        var join = Date(input.JoiningDate); var leave = input.LeavingDate is null ? (DateTime?)null : Date(input.LeavingDate);
        if (leave < join) throw PeopleFailure.Invalid();
        if (input.EmergencyContact is { } contact && (!Text(contact.Name, 100) || !Text(contact.Relationship, 60) || !Text(contact.Phone, 40))) throw PeopleFailure.Invalid();
        var pay = input.Payment;
        if (pay is not null && (!Digits(pay.PanNumber, 9, 9) || !Digits(pay.SsfNumber, 1, 30) || !Text(pay.BankName, 100, false) || !Text(pay.BankAccountName, 150, false) || !(pay.BankAccountNumber is null || (Text(pay.BankAccountNumber, 40) && pay.BankAccountNumber.All(char.IsAsciiLetterOrDigit))))) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        var entity = id ?? Guid.NewGuid();
        Guid user;
        if (id.HasValue)
        {
            // Match auth's user-before-session locking order; never allow HR to edit privileged identities.
            var linked = await c.QuerySingleOrDefaultAsync<(Guid Id, string AccountKind, string NormalizedEmail)>(Cmd("SELECT u.Id,u.AccountKind,u.NormalizedEmail FROM auth.Users u WITH(UPDLOCK) JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.UserId=u.Id WHERE e.OrganizationId=@Org AND e.Id=@Id;", new { Org, Id = entity }, tx, ct));
            if (linked.Id == Guid.Empty) throw PeopleFailure.Missing();
            if (linked.AccountKind != "Employee") throw new PeopleFailure("privileged_identity", 403, "A privileged administrator identity requires a separate operator process.");
            user = linked.Id;
            if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND (r.Code IN ('SuperAdmin','AdminHR') OR EXISTS(SELECT 1 FROM auth.RolePermissions rp JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND p.Code='auth.permissions.manage'));", new { Org, User = user }, tx, ct)) != 0)
                throw new PeopleFailure("privileged_identity", 403, "A privileged administrator identity requires a separate operator process.");
            if (!StringComparer.Ordinal.Equals(email, linked.NormalizedEmail) && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND (r.Code<>'Employee' OR EXISTS(SELECT 1 FROM auth.RolePermissions rp JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND p.Code NOT IN ('employees.read.own','attendance.read.own','attendance.write.own','leave.request.create','leave.read.own','holiday.select.own','attendance.correction.create','salary.read.own')));", new { Org, User = user }, tx, ct)) != 0)
                throw new PeopleFailure("privileged_identity", 403, "Changing this account's sign-in email requires a separate operator process.");
            var old = await EmployeeAsync(c, entity, tx, ct); CheckVersion(old, input.Version);
            if ((old.JoiningDate != join || old.LeavingDate != leave) && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM [leave].SimpleRequests WHERE OrganizationId=@Org AND EmployeeId=@Employee AND Status IN ('Pending','Approved') AND (StartDate<@Join OR (@Leave IS NOT NULL AND EndDate>@Leave));", new { Org, Employee = entity, Join = join, Leave = leave }, tx, ct)) != 0)
                throw PeopleFailure.Conflict("Employment dates conflict with pending or approved leave. Resolve those requests before changing the dates.");
            foreach (var table in new[] { "people.EmployeeEmploymentHistory", "people.EmployeeManagerAssignments", "people.ApprovalAssignments" })
            {
                var periodArgs = new { Org, Employee = entity, Join = join, Cutoff = leave?.AddDays(1) };
                if (await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM {table} WHERE OrganizationId=@Org AND EmployeeId=@Employee AND (EffectiveFrom<@Join OR (@Cutoff IS NOT NULL AND EffectiveFrom>=@Cutoff));", periodArgs, tx, ct)) != 0)
                    throw PeopleFailure.Conflict("Employment dates conflict with an existing assignment start date.");
                await c.ExecuteAsync(Cmd($"UPDATE {table} SET EffectiveTo=@Cutoff WHERE OrganizationId=@Org AND EmployeeId=@Employee AND @Cutoff IS NOT NULL AND (EffectiveTo IS NULL OR EffectiveTo>@Cutoff);", periodArgs, tx, ct));
            }
        }
        else
        {
            if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM auth.Users WITH(UPDLOCK,HOLDLOCK) WHERE OrganizationId=@Org AND NormalizedEmail=@Email;", new { Org, Email = email }, tx, ct)) != 0) throw PeopleFailure.Conflict("This email address already belongs to an account.");
            user = Guid.NewGuid();
            await c.ExecuteAsync(Cmd("INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible) VALUES(@User,@Org,@Email,@Normalized,@Display,'Employee','Inactive',0);", new { Org, User = user, Email = input.WorkEmail.Trim(), Normalized = email, Display = $"{input.FirstName.Trim()} {input.LastName.Trim()}" }, tx, ct));
        }
        var args = new { Org, Id = entity, User = user, EmployeeCode = input.EmployeeCode.Trim().ToUpperInvariant(), FirstName = input.FirstName.Trim(), LastName = input.LastName.Trim(), WorkEmail = input.WorkEmail.Trim(), Phone = input.Phone?.Trim(), JoiningDate = join, LeavingDate = leave, input.Status, EmergencyContactJson = input.EmergencyContact is null ? null : global::System.Text.Json.JsonSerializer.Serialize(input.EmergencyContact, ContactJson), PanNumber = Blank(pay?.PanNumber), SsfNumber = Blank(pay?.SsfNumber), BankName = Blank(pay?.BankName), BankAccountName = Blank(pay?.BankAccountName), BankAccountNumber = Blank(pay?.BankAccountNumber) };
        await c.ExecuteAsync(Cmd(id.HasValue ? "UPDATE people.Employees SET EmployeeCode=@EmployeeCode,FirstName=@FirstName,LastName=@LastName,WorkEmail=@WorkEmail,Phone=@Phone,JoiningDate=@JoiningDate,LeavingDate=@LeavingDate,Status=@Status,EmergencyContactJson=@EmergencyContactJson,PanNumber=@PanNumber,SsfNumber=@SsfNumber,BankName=@BankName,BankAccountName=@BankAccountName,BankAccountNumber=@BankAccountNumber,UpdatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Org AND Id=@Id;" : "INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,Phone,JoiningDate,LeavingDate,Status,EmergencyContactJson,PanNumber,SsfNumber,BankName,BankAccountName,BankAccountNumber) VALUES(@Id,@Org,@User,@EmployeeCode,@FirstName,@LastName,@WorkEmail,@Phone,@JoiningDate,@LeavingDate,@Status,@EmergencyContactJson,@PanNumber,@SsfNumber,@BankName,@BankAccountName,@BankAccountNumber);", args, tx, ct));
        // Date-dependent eligibility is also re-evaluated by authentication on every request.
        await c.ExecuteAsync(Cmd("UPDATE auth.Users SET EmployeeId=@Id,Email=@Email,NormalizedEmail=@Normalized,DisplayName=@Display,Status=CASE WHEN Status='Blocked' THEN 'Blocked' ELSE @Status END,IsEmploymentEligible=@Eligible,SecurityVersion=SecurityVersion+1,UpdatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Org AND Id=@User;", new { Org, Id = entity, User = user, Email = input.WorkEmail.Trim(), Normalized = email, Display = $"{input.FirstName.Trim()} {input.LastName.Trim()}", Status = input.Status == "Active" ? "Active" : "Inactive", Eligible = input.Status == "Active" }, tx, ct));
        await c.ExecuteAsync(Cmd("UPDATE auth.UserSessions SET RevokedAtUtc=SYSUTCDATETIME(),RevocationReason='employee_changed' WHERE OrganizationId=@Org AND UserId=@User AND RevokedAtUtc IS NULL; UPDATE t SET Status='Revoked',RevokedAtUtc=SYSUTCDATETIME() FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId WHERE s.OrganizationId=@Org AND s.UserId=@User AND t.Status='Active'; UPDATE auth.LoginOtps SET Status='Invalidated',InvalidatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Org AND UserId=@User AND Status='Active'; UPDATE d SET Status='Cancelled',EncryptedPayload=NULL,LeaseUntilUtc=NULL,LeaseOwner=NULL FROM auth.AuthEmailDispatches d JOIN auth.LoginOtps o ON o.OrganizationId=d.OrganizationId AND o.Id=d.LoginOtpId WHERE o.OrganizationId=@Org AND o.UserId=@User AND d.Status IN ('Pending','Leased');", new { Org, User = user }, tx, ct));
        if (!id.HasValue)
        {
            await c.ExecuteAsync(Cmd("IF NOT EXISTS(SELECT 1 FROM auth.Roles WHERE OrganizationId=@Org AND Code='Employee') BEGIN DECLARE @Role uniqueidentifier=NEWID(); INSERT auth.Roles(Id,OrganizationId,Code,Name,IsSystem) VALUES(@Role,@Org,'Employee','Employee',1); INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,@Role,Id FROM auth.Permissions WHERE Code IN ('employees.read.own','attendance.read.own','attendance.write.own','attendance.correction.create','holiday.select.own','leave.read.own','leave.request.create'); END; INSERT auth.UserRoles(OrganizationId,UserId,RoleId) SELECT @Org,@User,Id FROM auth.Roles WHERE OrganizationId=@Org AND Code='Employee';", new { Org, User = user }, tx, ct));
        }
        await AuditAsync(c, tx, actor, entity, id.HasValue ? "employee.updated" : "employee.created", ct);
        var result = await EmployeeAsync(c, entity, tx, ct);
        await tx.CommitAsync(ct);
        return result.ToItem();
    }
}
