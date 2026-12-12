using System.Data.Common;
using System.Net;
using Dapper;
using HRMS.Infrastructure.AuthDelivery;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.LeaveNotifications;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;

namespace HRMS.Infrastructure.CorrectionNotifications;

/// <summary>
/// Queues attendance-correction email inside the domain transaction: submissions and revisions go to administrators,
/// decisions go to the employee. Does nothing until migration 0022 has created the queue.
/// </summary>
public static class CorrectionEmailOutbox
{
    public static Task QueueAsync(SqlConnection connection, DbTransaction transaction, Guid organization, Guid request,
        string action, Guid eventId, DateTime now, CancellationToken cancellationToken)
    {
        if (action is not ("Submitted" or "Revised" or "Approved" or "Rejected" or "MoreInformationRequired")) return Task.CompletedTask;
        return connection.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'notify.CorrectionEmailOutbox') IS NOT NULL
                INSERT notify.CorrectionEmailOutbox(Id,OrganizationId,CorrectionRequestId,RecipientUserId,EventKey,Status,NextAttemptAtUtc,CreatedAtUtc)
                SELECT NEWID(),@Org,@Request,u.Id,CONCAT(@Event,':',CONVERT(varchar(36),u.Id)),'Pending',@Now,@Now
                FROM attendance.CorrectionRequests r
                JOIN people.Employees owner ON owner.OrganizationId=r.OrganizationId AND owner.Id=r.EmployeeId
                JOIN auth.Users u ON u.OrganizationId=r.OrganizationId AND u.Status='Active'
                WHERE r.OrganizationId=@Org AND r.Id=@Request AND (
                    (@ToReviewers=0 AND u.Id=owner.UserId)
                    OR (@ToReviewers=1 AND (owner.UserId IS NULL OR u.Id<>owner.UserId) AND (u.EmployeeId IS NULL OR u.EmployeeId<>r.EmployeeId) AND (
                        SELECT COUNT(DISTINCT p.Code) FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                        JOIN auth.Permissions p ON p.Id=rp.PermissionId
                        WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code IN ('attendance.correction.approve','attendance.correction.manage'))=2));
            """, new { Org = organization, Request = request, Event = eventId.ToString("N"), ToReviewers = action is "Submitted" or "Revised", Now = now },
            transaction, commandTimeout: 10, cancellationToken: cancellationToken));
    }
}

public sealed record CorrectionEmailMessage(Guid DeliveryId, Guid RequestId, string Recipient);

public interface ICorrectionEmailSender
{
    Task SendAsync(CorrectionEmailMessage message, CancellationToken cancellationToken);
}

public static class CorrectionEmailTemplate
{
    public const string Subject = "SparklingGlam attendance request update";
    public static string Body(string publicAppUrl, Guid requestId) =>
        "An attendance request needs your attention. Sign in to SparklingGlam HRMS to review its current status.\n\n" +
        publicAppUrl.TrimEnd('/') + "/app/attendance-corrections/" + requestId.ToString("D") +
        "\n\nThis email does not contain the request details. Access is checked when you sign in.";
}

/// <summary>Sends with the same SMTP settings and public link as leave email.</summary>
public sealed class SmtpCorrectionEmailSender(IOptions<SmtpOptions> smtp, IOptions<LeaveNotificationOptions> notifications,
    IHostEnvironment environment) : ICorrectionEmailSender
{
    public async Task SendAsync(CorrectionEmailMessage delivery, CancellationToken cancellationToken)
    {
        if (!notifications.Value.IsValid(environment.IsDevelopment())) throw new InvalidOperationException("Notification URL is invalid.");
        var settings = smtp.Value;
        if (!settings.IsValid(environment.IsDevelopment())) throw new InvalidOperationException("Email transport is invalid.");
        var loopback = settings.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(settings.Host, out var address) && IPAddress.IsLoopback(address));
        var localCapture = settings.AllowLocalUnencrypted && environment.IsDevelopment() && loopback;
        if (settings.AllowLocalUnencrypted && !localCapture) throw new InvalidOperationException("Unencrypted SMTP is limited to local development capture.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var client = new SmtpClient { Timeout = 10_000 };
        var mode = localCapture ? SecureSocketOptions.None : settings.UseImplicitTls ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls;
        await client.ConnectAsync(settings.Host, settings.Port, mode, timeout.Token);
        if (!string.IsNullOrWhiteSpace(settings.Username)) await client.AuthenticateAsync(settings.Username, settings.Password ?? "", timeout.Token);
        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(delivery.Recipient));
        message.Subject = CorrectionEmailTemplate.Subject;
        message.MessageId = $"correction-{delivery.DeliveryId:N}@hrms.local";
        message.Body = new TextPart("plain") { Text = CorrectionEmailTemplate.Body(notifications.Value.PublicAppUrl, delivery.RequestId) };
        await client.SendAsync(message, timeout.Token);
        await client.DisconnectAsync(true, timeout.Token);
    }
}

/// <summary>At-least-once delivery with the same claim, lease and retry rules as the leave email dispatcher.</summary>
public sealed class CorrectionEmailDispatcher(SqlConnectionFactory connections, IOptions<AuthOptions> authentication,
    ICorrectionEmailSender sender, TimeProvider clock, ILogger<CorrectionEmailDispatcher> logger)
{
    public async Task<bool> DispatchOneAsync(CancellationToken cancellationToken)
    {
        var organization = authentication.Value.OrganizationId;
        var now = clock.GetUtcNow().UtcDateTime;
        var claimOwner = Guid.NewGuid().ToString("N");
        const int maximum = LeaveEmailDispatcher.MaximumAttempts;
        await using var connection = await connections.OpenAsync(cancellationToken);
        CommandDefinition Cmd(string sql, object? args) => new(sql, args, commandTimeout: 5, cancellationToken: cancellationToken);
        // The queue exists only after migration 0022.
        if (!await connection.ExecuteScalarAsync<bool>(Cmd("SELECT CONVERT(bit,CASE WHEN OBJECT_ID(N'notify.CorrectionEmailOutbox') IS NULL THEN 0 ELSE 1 END);", null))) return false;
        await connection.ExecuteAsync(Cmd("""
            UPDATE notify.CorrectionEmailOutbox SET Status='Failed',LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode='attempt-limit'
            WHERE OrganizationId=@Org AND AttemptCount>=@Maximum AND (Status='Pending' OR (Status='Processing' AND LeaseUntilUtc<=@Now));
            """, new { Org = organization, Maximum = maximum, Now = now }));
        var delivery = await connection.QuerySingleOrDefaultAsync<Delivery>(Cmd("""
            ;WITH candidate AS (
                SELECT TOP(1) Id,CorrectionRequestId,RecipientUserId,Status,AttemptCount,LeaseOwner,LeaseUntilUtc
                FROM notify.CorrectionEmailOutbox WITH(UPDLOCK,READPAST,ROWLOCK)
                WHERE OrganizationId=@Org AND AttemptCount<@Maximum AND NextAttemptAtUtc<=@Now
                  AND (Status='Pending' OR (Status='Processing' AND LeaseUntilUtc<=@Now))
                ORDER BY CreatedAtUtc,Id
            )
            UPDATE candidate SET Status='Processing',AttemptCount=AttemptCount+1,LeaseOwner=@Owner,LeaseUntilUtc=DATEADD(second,60,@Now)
            OUTPUT inserted.Id,inserted.CorrectionRequestId,inserted.RecipientUserId,inserted.AttemptCount;
            """, new { Org = organization, Maximum = maximum, Now = now, Owner = claimOwner }));
        if (delivery is null) return false;

        var outcome = "Suppressed";
        string? failure = null;
        try
        {
            // Re-check the mailbox and access after the claim. A reviewer is told only while the request is still pending.
            var recipient = await connection.QuerySingleOrDefaultAsync<Recipient>(Cmd("""
                SELECT u.Email,u.AccountKind,u.EmployeeId,g.TimeZoneId,e.Status EmploymentStatus,e.JoiningDate,e.LeavingDate
                FROM auth.Users u
                JOIN org.Organizations g ON g.Id=u.OrganizationId AND g.Status='Active'
                JOIN attendance.CorrectionRequests r ON r.OrganizationId=u.OrganizationId AND r.Id=@Request
                JOIN people.Employees owner ON owner.OrganizationId=r.OrganizationId AND owner.Id=r.EmployeeId
                LEFT JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
                WHERE u.OrganizationId=@Org AND u.Id=@Recipient AND u.Status='Active' AND u.IsEmploymentEligible=1
                  AND (owner.UserId=u.Id OR (r.Status='Pending' AND (
                        SELECT COUNT(DISTINCT p.Code) FROM auth.UserRoles ur JOIN auth.RolePermissions rp ON rp.OrganizationId=ur.OrganizationId AND rp.RoleId=ur.RoleId
                        JOIN auth.Permissions p ON p.Id=rp.PermissionId
                        WHERE ur.OrganizationId=u.OrganizationId AND ur.UserId=u.Id AND p.Code IN ('attendance.correction.approve','attendance.correction.manage'))=2));
                """, new { Org = organization, Request = delivery.CorrectionRequestId, Recipient = delivery.RecipientUserId }));
            var eligible = recipient is not null && (recipient.EmployeeId.HasValue
                ? EmploymentEligibility.IsEligible(clock.GetUtcNow().UtcDateTime, recipient.TimeZoneId, recipient.EmploymentStatus, recipient.JoiningDate, recipient.LeavingDate)
                : recipient.AccountKind == "Administrator");
            if (eligible)
            {
                await sender.SendAsync(new(delivery.Id, delivery.CorrectionRequestId, recipient!.Email), cancellationToken);
                outcome = "Sent";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            outcome = delivery.AttemptCount >= maximum ? "Failed" : "Pending";
            failure = "delivery-unavailable";
            logger.LogWarning("Correction email delivery {Outcome}; category {Category}; attempt {Attempt}", outcome, failure, delivery.AttemptCount);
        }
        now = clock.GetUtcNow().UtcDateTime;
        await connection.ExecuteAsync(Cmd("""
            UPDATE notify.CorrectionEmailOutbox SET Status=@Status,LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode=@Failure,
                SentAtUtc=CASE WHEN @Status='Sent' THEN @Now ELSE NULL END,NextAttemptAtUtc=DATEADD(second,@Delay,@Now)
            WHERE OrganizationId=@Org AND Id=@Id AND Status='Processing' AND LeaseOwner=@Owner;
            """, new { Org = organization, delivery.Id, Owner = claimOwner, Status = outcome, Failure = failure, Now = now, Delay = LeaveEmailDispatcher.RetryDelaySeconds(delivery.AttemptCount) }));
        return true;
    }

    private sealed class Delivery
    {
        public Guid Id { get; set; }
        public Guid CorrectionRequestId { get; set; }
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
