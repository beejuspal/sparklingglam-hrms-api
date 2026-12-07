using Dapper;
using HRMS.Infrastructure.Authentication;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.EmployeeAdministration;

/// <summary>Operator-only assignment of the fixed Manager role. Never registered as a public API.</summary>
public static class ManagerRoleOperator
{
    public static async Task<bool> ApplyAsync(SqlConnection connection, SqlTransaction transaction, Guid organization,
        string normalizedEmail, bool enabled, DateTime utcNow, CancellationToken ct)
    {
        static CommandDefinition Command(string sql, object parameters, SqlTransaction tx, CancellationToken cancellation) => new(sql, parameters, tx, commandTimeout: 15, cancellationToken: cancellation);
        var gate = await connection.ExecuteScalarAsync<int>(Command("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@Resource,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;", new { Resource = $"people:{organization:N}" }, transaction, ct));
        if (gate < 0) throw new InvalidOperationException("The organization is being updated.");
        var target = await connection.QuerySingleOrDefaultAsync<Target>(Command("""
            SELECT u.Id,u.AccountKind,u.Status,u.IsEmploymentEligible,g.Status OrganizationStatus,g.TimeZoneId,
                   e.Status EmploymentStatus,e.JoiningDate,e.LeavingDate
            FROM auth.Users u WITH(UPDLOCK) JOIN org.Organizations g ON g.Id=u.OrganizationId
            JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
            WHERE u.OrganizationId=@Organization AND u.NormalizedEmail=@Email;
            """, new { Organization = organization, Email = normalizedEmail }, transaction, ct));
        if (target is null || target.AccountKind != "Employee") throw new InvalidOperationException("A linked employee account is required.");
        var privileged = await connection.ExecuteScalarAsync<int>(Command("""
            SELECT COUNT(*) FROM auth.UserRoles ur JOIN auth.Roles r ON r.OrganizationId=ur.OrganizationId AND r.Id=ur.RoleId
            WHERE ur.OrganizationId=@Organization AND ur.UserId=@User AND (r.Code IN ('SuperAdmin','AdminHR') OR EXISTS(
                SELECT 1 FROM auth.RolePermissions rp JOIN auth.Permissions p ON p.Id=rp.PermissionId
                WHERE rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id AND p.Code='auth.permissions.manage'));
            """, new { Organization = organization, User = target.Id }, transaction, ct));
        if (privileged != 0) throw new InvalidOperationException("A privileged administrator identity requires a separate process.");
        if (enabled && (target.Status != "Active" || target.OrganizationStatus != "Active" || !target.IsEmploymentEligible ||
            !EmploymentEligibility.IsEligible(utcNow, target.TimeZoneId, target.EmploymentStatus, target.JoiningDate, target.LeavingDate)))
            throw new InvalidOperationException("Only an eligible active employee can become a manager.");
        var role = await connection.QuerySingleOrDefaultAsync<Guid?>(Command("SELECT Id FROM auth.Roles WHERE OrganizationId=@Organization AND Code='Manager' AND IsSystem=1;", new { Organization = organization }, transaction, ct))
            ?? throw new InvalidOperationException("The system Manager role is unavailable.");
        var parameters = new { Organization = organization, User = target.Id, Role = role, Now = utcNow, Enabled = enabled, Correlation = Guid.NewGuid().ToString("N") };
        var changed = await connection.ExecuteAsync(Command(enabled ? """
            INSERT auth.UserRoles(OrganizationId,UserId,RoleId)
            SELECT @Organization,@User,@Role WHERE NOT EXISTS(SELECT 1 FROM auth.UserRoles WHERE OrganizationId=@Organization AND UserId=@User AND RoleId=@Role);
            """ : "DELETE FROM auth.UserRoles WHERE OrganizationId=@Organization AND UserId=@User AND RoleId=@Role;", parameters, transaction, ct));
        if (changed == 0) return false;
        await connection.ExecuteAsync(Command("""
            UPDATE auth.Users SET SecurityVersion=SecurityVersion+1,UpdatedAtUtc=@Now WHERE OrganizationId=@Organization AND Id=@User;
            UPDATE auth.UserSessions SET RevokedAtUtc=@Now,RevocationReason='operator-manager-role-changed' WHERE OrganizationId=@Organization AND UserId=@User AND RevokedAtUtc IS NULL;
            UPDATE t SET Status='Revoked',RevokedAtUtc=@Now FROM auth.RefreshTokens t JOIN auth.UserSessions s ON s.OrganizationId=t.OrganizationId AND s.Id=t.UserSessionId
            WHERE s.OrganizationId=@Organization AND s.UserId=@User AND t.Status='Active';
            UPDATE auth.LoginOtps SET Status='Invalidated',InvalidatedAtUtc=@Now WHERE OrganizationId=@Organization AND UserId=@User AND Status='Active';
            UPDATE d SET Status='Cancelled',EncryptedPayload=NULL,LeaseUntilUtc=NULL,LeaseOwner=NULL
            FROM auth.AuthEmailDispatches d JOIN auth.LoginOtps o ON o.OrganizationId=d.OrganizationId AND o.Id=d.LoginOtpId
            WHERE o.OrganizationId=@Organization AND o.UserId=@User AND d.Status IN ('Pending','Leased');
            INSERT auth.AuthenticationAuditLogs(Id,OrganizationId,UserId,Action,Outcome,CorrelationId)
            VALUES(NEWID(),@Organization,@User,'OperatorManagerRoleChanged',CASE WHEN @Enabled=1 THEN 'Assigned' ELSE 'Removed' END,@Correlation);
            """, parameters, transaction, ct));
        return true;
    }

    private sealed class Target
    {
        public Guid Id { get; set; }
        public string AccountKind { get; set; } = "";
        public string Status { get; set; } = "";
        public bool IsEmploymentEligible { get; set; }
        public string OrganizationStatus { get; set; } = "";
        public string TimeZoneId { get; set; } = "";
        public string EmploymentStatus { get; set; } = "";
        public DateTime JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
    }
}
