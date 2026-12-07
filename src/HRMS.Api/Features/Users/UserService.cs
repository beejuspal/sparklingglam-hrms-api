using System.Data.Common;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace HRMS.Api.Features.Users;

/// <summary>
/// SuperAdmin user management (users.manage). Sign-in is passwordless email OTP, so an account is an email, a name, roles and a status.
/// Administrator accounts have no employee record and may hold SuperAdmin, AdminHR or Finance. Employee accounts are created by People
/// and always keep the Employee role. Every role or status change revokes the user's sessions in the same transaction.
/// </summary>
public sealed class UserService(SqlConnectionFactory connections, IOptions<AuthOptions> authentication, TimeProvider clock)
{
    public const string Permission = "users.manage";
    private static readonly string[] AllRoles = ["SuperAdmin", "AdminHR", "Finance", "Manager", "Employee"];
    private static readonly string[] AdministratorRoles = ["SuperAdmin", "AdminHR", "Finance"];
    private Guid Org => authentication.Value.OrganizationId;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private static CommandDefinition Cmd(string sql, object? args, DbTransaction? tx, CancellationToken ct) => new(sql, args, tx, commandTimeout: 30, cancellationToken: ct);

    public async Task<UserItem[]> ListAsync(MeResponse me, CancellationToken ct)
    {
        Require(me);
        await using var c = await connections.OpenAsync(ct);
        return await UsersAsync(c, null, null, ct);
    }

    public async Task<UserItem> CreateAsync(MeResponse me, UserCreateInput input, CancellationToken ct)
    {
        Require(me);
        var email = AuthService.NormalizeEmail(input.Email) ?? throw Invalid("Enter a valid email address.");
        var name = input.DisplayName?.Trim() ?? "";
        if (name.Length is 0 or > 200 || name.Any(char.IsControl)) throw Invalid("Enter a display name of up to 200 characters.");
        var key = input.IdempotencyKey?.Trim() ?? "";
        if (key.Length is < 8 or > 64 || key.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')) throw PeopleFailure.Invalid();
        var roles = Roles(input.Roles);
        if (roles.Length == 0 || roles.Any(role => !AdministratorRoles.Contains(role)))
            throw Invalid("A new account can hold SuperAdmin, AdminHR or Finance. Add employees on the People page, then give them roles here.");

        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        var earlier = await c.QuerySingleOrDefaultAsync<Guid?>(Cmd("SELECT TOP(1) UserId FROM auth.AuthenticationAuditLogs WHERE OrganizationId=@Org AND Action='UserCreated' AND CorrelationId=@Key;", new { Org, Key = key }, tx, ct));
        if (earlier is { } existing)
        {
            var replay = (await UsersAsync(c, tx, existing, ct)).SingleOrDefault() ?? throw PeopleFailure.Missing();
            if (!StringComparer.OrdinalIgnoreCase.Equals(replay.Email, input.Email.Trim())) throw PeopleFailure.Conflict("This request key was already used for a different account.");
            await tx.CommitAsync(ct); return replay;
        }
        if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM auth.Users WITH(UPDLOCK,HOLDLOCK) WHERE NormalizedEmail=@Email;", new { Email = email }, tx, ct)) != 0)
            throw PeopleFailure.Conflict("This email address already belongs to an account.");
        var user = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("""
            INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible)
            VALUES(@User,@Org,@Email,@Normalized,@Name,'Administrator','Active',1);
            """, new { Org, User = user, Email = input.Email.Trim(), Normalized = email, Name = name }, tx, ct));
        await SetRolesAsync(c, tx, user, roles, ct);
        await AuditAsync(c, tx, me, user, "UserCreated", key, ct);
        await EnsureSuperAdminAsync(c, tx, ct);
        var created = (await UsersAsync(c, tx, user, ct)).Single();
        await tx.CommitAsync(ct); return created;
    }

    public async Task<UserItem> ChangeRolesAsync(MeResponse me, Guid id, UserRolesInput input, CancellationToken ct)
    {
        Require(me);
        var roles = Roles(input.Roles);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        var target = await TargetAsync(c, tx, id, input.Version, ct);
        if (target.EmployeeId is null && (roles.Length == 0 || roles.Any(role => !AdministratorRoles.Contains(role))))
            throw Invalid("An account without an employee record can hold SuperAdmin, AdminHR or Finance.");
        if (target.EmployeeId is not null && !roles.Contains("Employee")) throw Invalid("An employee's account always keeps the Employee role.");
        if (id == me.Id && me.Roles.Contains("SuperAdmin") && !roles.Contains("SuperAdmin")) throw Invalid("You cannot remove your own SuperAdmin role.");
        var current = (await c.QueryAsync<string>(Cmd("SELECT r.Code FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId WHERE ur.OrganizationId=@Org AND ur.UserId=@User;", new { Org, User = id }, tx, ct))).ToHashSet(StringComparer.Ordinal);
        if (!current.SetEquals(roles))
        {
            await SetRolesAsync(c, tx, id, roles, ct);
            await RevokeAsync(c, tx, id, "roles_changed", ct);
            await AuditAsync(c, tx, me, id, "UserRolesChanged", Guid.NewGuid().ToString("N"), ct);
            await EnsureSuperAdminAsync(c, tx, ct);
        }
        var result = (await UsersAsync(c, tx, id, ct)).Single();
        await tx.CommitAsync(ct); return result;
    }

    public async Task<UserItem> ChangeStatusAsync(MeResponse me, Guid id, UserStatusInput input, CancellationToken ct)
    {
        Require(me);
        if (id == me.Id && !input.Active) throw Invalid("You cannot deactivate your own account.");
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        await LockAsync(c, tx, ct);
        await TargetAsync(c, tx, id, input.Version, ct);
        // Deactivated accounts are Blocked; People keeps Blocked when it edits the employee. Reactivation follows the employee's own status.
        var changed = await c.ExecuteAsync(Cmd(input.Active ? """
            UPDATE u SET Status=CASE WHEN u.EmployeeId IS NULL THEN 'Active' WHEN e.Status='Active' THEN 'Active' ELSE 'Inactive' END,
                IsEmploymentEligible=CASE WHEN u.EmployeeId IS NULL THEN 1 ELSE u.IsEmploymentEligible END,UpdatedAtUtc=SYSUTCDATETIME()
            FROM auth.Users u LEFT JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId
            WHERE u.OrganizationId=@Org AND u.Id=@User AND u.Status='Blocked';
            """ : "UPDATE auth.Users SET Status='Blocked',UpdatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Org AND Id=@User AND Status<>'Blocked';",
            new { Org, User = id }, tx, ct));
        if (changed != 0)
        {
            await RevokeAsync(c, tx, id, input.Active ? "account_activated" : "account_deactivated", ct);
            await AuditAsync(c, tx, me, id, input.Active ? "UserActivated" : "UserDeactivated", Guid.NewGuid().ToString("N"), ct);
            await EnsureSuperAdminAsync(c, tx, ct);
        }
        var result = (await UsersAsync(c, tx, id, ct)).Single();
        await tx.CommitAsync(ct); return result;
    }

    private static void Require(MeResponse me)
    {
        if (!me.Permissions.Contains(Permission, StringComparer.Ordinal)) throw new PeopleFailure("forbidden", 403, "Only a SuperAdmin can manage user accounts.");
    }

    private static PeopleFailure Invalid(string message) => new("invalid_user_request", 400, message);

    private static string[] Roles(string[]? input)
    {
        var roles = (input ?? []).Select(role => role?.Trim() ?? "").Distinct(StringComparer.Ordinal).ToArray();
        if (roles.Length > AllRoles.Length || roles.Any(role => !AllRoles.Contains(role))) throw Invalid("Choose roles from SuperAdmin, AdminHR, Finance, Manager and Employee.");
        return roles;
    }

    private async Task LockAsync(SqlConnection c, DbTransaction tx, CancellationToken ct)
    {
        var result = await c.ExecuteScalarAsync<int>(Cmd("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            new { Resource = $"users:{Org:N}" }, tx, ct));
        if (result < 0) throw PeopleFailure.Conflict("User accounts are being changed. Try again.");
    }

    private async Task<TargetRow> TargetAsync(SqlConnection c, DbTransaction tx, Guid id, string? version, CancellationToken ct)
    {
        var target = await c.QuerySingleOrDefaultAsync<TargetRow>(Cmd("SELECT Id,EmployeeId,Version FROM auth.Users WITH(UPDLOCK) WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct))
            ?? throw PeopleFailure.Missing();
        if (version is null || !string.Equals(Convert.ToBase64String(target.Version), version, StringComparison.Ordinal)) throw PeopleFailure.Stale();
        return target;
    }

    private async Task SetRolesAsync(SqlConnection c, DbTransaction tx, Guid user, string[] roles, CancellationToken ct)
    {
        var known = (await c.QueryAsync<string>(Cmd("SELECT Code FROM auth.Roles WHERE OrganizationId=@Org AND Code IN @Roles;", new { Org, Roles = roles }, tx, ct))).Count();
        if (known != roles.Length) throw PeopleFailure.Conflict("A selected role is not set up for this organization.");
        await c.ExecuteAsync(Cmd("""
            DELETE ur FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId
            WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND r.Code NOT IN @Roles;
            INSERT auth.UserRoles(OrganizationId,UserId,RoleId) SELECT @Org,@User,r.Id FROM auth.Roles r
            WHERE r.OrganizationId=@Org AND r.Code IN @Roles AND NOT EXISTS(SELECT 1 FROM auth.UserRoles ur WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND ur.RoleId=r.Id);
            """, new { Org, User = user, Roles = roles.Length == 0 ? [""] : roles }, tx, ct));
    }

    /// <summary>Same revocation as the operator role tools: new security version, sessions and refresh tokens revoked, pending sign-in codes cancelled.</summary>
    private async Task RevokeAsync(SqlConnection c, DbTransaction tx, Guid user, string reason, CancellationToken ct) =>
        await c.ExecuteAsync(Cmd("""
            UPDATE auth.Users SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@User;
            UPDATE auth.UserSessions SET RevokedAtUtc=@Now,RevocationReason=@Reason WHERE OrganizationId=@Org AND UserId=@User AND RevokedAtUtc IS NULL;
            UPDATE t SET Status='Revoked',RevokedAtUtc=@Now FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId
            WHERE s.OrganizationId=@Org AND s.UserId=@User AND t.Status='Active';
            UPDATE auth.LoginOtps SET Status='Invalidated',InvalidatedAtUtc=@Now WHERE OrganizationId=@Org AND UserId=@User AND Status='Active';
            UPDATE d SET Status='Cancelled',EncryptedPayload=NULL,LeaseUntilUtc=NULL,LeaseOwner=NULL
            FROM auth.AuthEmailDispatches d JOIN auth.LoginOtps o ON o.OrganizationId=d.OrganizationId AND o.Id=d.LoginOtpId
            WHERE o.OrganizationId=@Org AND o.UserId=@User AND d.Status IN ('Pending','Leased');
            """, new { Org, User = user, Now, Reason = reason }, tx, ct));

    private async Task AuditAsync(SqlConnection c, DbTransaction tx, MeResponse actor, Guid user, string action, string correlation, CancellationToken ct) =>
        await c.ExecuteAsync(Cmd("INSERT auth.AuthenticationAuditLogs(Id,OrganizationId,UserId,Action,Outcome,CorrelationId) VALUES(NEWID(),@Org,@User,@Action,@Outcome,@Correlation);",
            new { Org, User = user, Action = action, Outcome = "by " + actor.Id.ToString("N"), Correlation = correlation }, tx, ct));

    private async Task EnsureSuperAdminAsync(SqlConnection c, DbTransaction tx, CancellationToken ct)
    {
        var active = await c.ExecuteScalarAsync<int>(Cmd("""
            SELECT COUNT(*) FROM auth.Users u WHERE u.OrganizationId=@Org AND u.Status='Active' AND EXISTS(
                SELECT 1 FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId
                WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND r.Code='SuperAdmin');
            """, new { Org }, tx, ct));
        if (active == 0) throw new PeopleFailure("last_super_admin", 409, "At least one active SuperAdmin must remain.");
    }

    private async Task<UserItem[]> UsersAsync(SqlConnection c, DbTransaction? tx, Guid? only, CancellationToken ct)
    {
        var rows = (await c.QueryAsync<UserRow>(Cmd("""
            SELECT u.Id,u.Email,u.DisplayName,u.AccountKind,u.Status,u.IsEmploymentEligible,u.EmployeeId,e.EmployeeCode,u.LastAuthenticatedAtUtc,u.Version,
                (SELECT STRING_AGG(r.Code,',') FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId
                 WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id) RoleCodes
            FROM auth.Users u LEFT JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId
            WHERE u.OrganizationId=@Org AND (@Only IS NULL OR u.Id=@Only) ORDER BY u.DisplayName,u.Email;
            """, new { Org, Only = only }, tx, ct))).ToArray();
        return rows.Select(row => new UserItem(row.Id, row.Email, row.DisplayName, row.AccountKind, row.Status, row.Status == "Active" && row.IsEmploymentEligible,
            row.EmployeeId, row.EmployeeCode, (row.RoleCodes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).OrderBy(code => Array.IndexOf(AllRoles, code)).ToArray(),
            row.LastAuthenticatedAtUtc is { } seen ? DateTime.SpecifyKind(seen, DateTimeKind.Utc) : null, Convert.ToBase64String(row.Version))).ToArray();
    }

    private sealed class TargetRow
    {
        public Guid Id { get; set; }
        public Guid? EmployeeId { get; set; }
        public byte[] Version { get; set; } = [];
    }

    private sealed class UserRow
    {
        public Guid Id { get; set; }
        public string Email { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string AccountKind { get; set; } = "";
        public string Status { get; set; } = "";
        public bool IsEmploymentEligible { get; set; }
        public Guid? EmployeeId { get; set; }
        public string? EmployeeCode { get; set; }
        public DateTime? LastAuthenticatedAtUtc { get; set; }
        public byte[] Version { get; set; } = [];
        public string? RoleCodes { get; set; }
    }
}
