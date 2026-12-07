using Dapper;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HRMS.Infrastructure.LeaveNotifications;

/// <summary>At-least-once SMTP delivery. Queue claims and acknowledgement are fenced by a fresh per-claim owner token.</summary>
public sealed class LeaveEmailDispatcher(SqlConnectionFactory connections, IOptions<AuthOptions> authentication,
    ILeaveEmailSender sender, TimeProvider clock, ILogger<LeaveEmailDispatcher> logger)
{
    public const int MaximumAttempts = 8;
    public static int RetryDelaySeconds(int attempt) => Math.Min(3600, 30 * (1 << Math.Clamp(attempt - 1, 0, 7)));

    public async Task<bool> DispatchOneAsync(CancellationToken cancellationToken)
    {
        var organization = authentication.Value.OrganizationId;
        var now = clock.GetUtcNow().UtcDateTime;
        var claimOwner = Guid.NewGuid().ToString("N");
        await using var connection = await connections.OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE notify.SimpleLeaveEmailOutbox SET Status='Failed',LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode='attempt-limit'
            WHERE OrganizationId=@Org AND AttemptCount>=@Maximum AND
                (Status='Pending' OR (Status='Processing' AND LeaseUntilUtc<=@Now));
            """, new { Org = organization, Maximum = MaximumAttempts, Now = now }, commandTimeout: 5, cancellationToken: cancellationToken));
        var delivery = await connection.QuerySingleOrDefaultAsync<Delivery>(new CommandDefinition("""
            ;WITH candidate AS (
                SELECT TOP(1) Id,OrganizationId,LeaveRequestId,RecipientUserId,Status,AttemptCount,LeaseOwner,LeaseUntilUtc,NextAttemptAtUtc
                FROM notify.SimpleLeaveEmailOutbox WITH(UPDLOCK,READPAST,ROWLOCK)
                WHERE OrganizationId=@Org AND AttemptCount<@Maximum AND NextAttemptAtUtc<=@Now
                  AND (Status='Pending' OR (Status='Processing' AND LeaseUntilUtc<=@Now))
                ORDER BY CreatedAtUtc,Id
            )
            UPDATE candidate SET Status='Processing',AttemptCount=AttemptCount+1,LeaseOwner=@Owner,LeaseUntilUtc=DATEADD(second,60,@Now)
            OUTPUT inserted.Id,inserted.LeaveRequestId,inserted.RecipientUserId,inserted.AttemptCount;
            """, new { Org = organization, Maximum = MaximumAttempts, Now = now, Owner = claimOwner }, commandTimeout: 5, cancellationToken: cancellationToken));
        if (delivery is null) return false;

        var outcome = "Suppressed";
        string? failure = null;
        try
        {
            // Re-resolve the current mailbox and access after claim. Never persist recipient addresses or leave details in the outbox.
            var zone = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT TimeZoneId FROM org.Organizations WHERE Id=@Org AND Status='Active';", new { Org = organization },
                commandTimeout: 5, cancellationToken: cancellationToken));
            var today = zone is null ? (DateTime?)null : TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZoneInfo.FindSystemTimeZoneById(zone)).Date;
            var recipient = await connection.QuerySingleOrDefaultAsync<Recipient>(new CommandDefinition("""
                SELECT u.Email,u.AccountKind,u.EmployeeId,g.TimeZoneId,e.Status EmploymentStatus,e.JoiningDate,e.LeavingDate
                FROM auth.Users u
                JOIN org.Organizations g ON g.Id=u.OrganizationId AND g.Status='Active'
                JOIN [leave].SimpleRequests r ON r.OrganizationId=u.OrganizationId AND r.Id=@Request
                JOIN people.Employees owner ON owner.OrganizationId=r.OrganizationId AND owner.Id=r.EmployeeId
                LEFT JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
                WHERE u.OrganizationId=@Org AND u.Id=@Recipient AND u.Status='Active' AND u.IsEmploymentEligible=1
                  AND @Today IS NOT NULL AND (
                    (owner.UserId=u.Id AND EXISTS(
                      SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                      JOIN auth.Permissions p ON p.Id=rp.PermissionId
                      WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code IN ('leave.read.own','leave.request.create')))
                    OR ((owner.UserId IS NULL OR owner.UserId<>u.Id) AND (u.EmployeeId IS NULL OR u.EmployeeId<>r.EmployeeId)
                      AND r.Status='Pending' AND EXISTS(
                    SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                    JOIN auth.Permissions p ON p.Id=rp.PermissionId
                    WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code='leave.request.approve')
                      AND (EXISTS(
                        SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                        JOIN auth.Permissions p ON p.Id=rp.PermissionId
                        WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code IN ('leave.read.all','leave.request.manage'))
                        OR (EXISTS(
                          SELECT 1 FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                          JOIN auth.Permissions p ON p.Id=rp.PermissionId
                          WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code='leave.read.team')
                          AND EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments m
                            WHERE m.OrganizationId=u.OrganizationId AND m.EmployeeId=r.EmployeeId AND m.ManagerEmployeeId=u.EmployeeId
                              AND m.EffectiveFrom<=@Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo>@Today))))));
                """, new { Org = organization, Request = delivery.LeaveRequestId, Recipient = delivery.RecipientUserId, Today = today },
                commandTimeout: 5, cancellationToken: cancellationToken));
            var eligible = recipient is not null &&
                (recipient.EmployeeId.HasValue
                    ? EmploymentEligibility.IsEligible(clock.GetUtcNow().UtcDateTime, recipient.TimeZoneId, recipient.EmploymentStatus, recipient.JoiningDate, recipient.LeavingDate)
                    : recipient.AccountKind == "Administrator");
            if (eligible)
            {
                await sender.SendAsync(new(delivery.Id, delivery.LeaveRequestId, recipient!.Email), cancellationToken);
                outcome = "Sent";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            outcome = delivery.AttemptCount >= MaximumAttempts ? "Failed" : "Pending";
            failure = "delivery-unavailable";
            logger.LogWarning("Leave email delivery {Outcome}; category {Category}; attempt {Attempt}", outcome, failure, delivery.AttemptCount);
        }
        now = clock.GetUtcNow().UtcDateTime;
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE notify.SimpleLeaveEmailOutbox SET Status=@Status,LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode=@Failure,
                SentAtUtc=CASE WHEN @Status='Sent' THEN @Now ELSE NULL END,NextAttemptAtUtc=DATEADD(second,@Delay,@Now)
            WHERE OrganizationId=@Org AND Id=@Id AND Status='Processing' AND LeaseOwner=@Owner;
            """, new { Org = organization, delivery.Id, Owner = claimOwner, Status = outcome, Failure = failure, Now = now, Delay = RetryDelaySeconds(delivery.AttemptCount) },
            commandTimeout: 5, cancellationToken: cancellationToken));
        return true;
    }

    private sealed class Delivery
    {
        public Guid Id { get; set; }
        public Guid LeaveRequestId { get; set; }
        public Guid RecipientUserId { get; set; }
        public int AttemptCount { get; set; }
    }
    private sealed class Recipient
    {
        public string Email { get; set; } = "";
        public string AccountKind { get; set; } = "";
        public Guid? EmployeeId { get; set; }
        public string TimeZoneId { get; set; } = "";
        public string? EmploymentStatus { get; set; }
        public DateTime? JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
    }
}
