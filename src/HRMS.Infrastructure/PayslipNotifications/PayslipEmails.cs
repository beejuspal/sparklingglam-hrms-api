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

namespace HRMS.Infrastructure.PayslipNotifications;

/// <summary>Queues one "your payslip is ready" email per employee when a payroll run is approved. The email holds no amounts.</summary>
public static class PayslipEmailOutbox
{
    public static Task QueueAsync(SqlConnection connection, DbTransaction transaction, Guid organization, Guid run, DateTime now, CancellationToken cancellationToken)
        => connection.ExecuteAsync(new CommandDefinition("""
            IF OBJECT_ID(N'notify.PayslipEmailOutbox') IS NOT NULL
                INSERT notify.PayslipEmailOutbox(Id,OrganizationId,RunLineId,RecipientUserId,EventKey,Status,NextAttemptAtUtc,CreatedAtUtc)
                SELECT NEWID(),@Org,l.Id,e.UserId,CONCAT('payslip:',CONVERT(varchar(36),l.Id)),'Pending',@Now,@Now
                FROM payroll.RunLines l
                JOIN people.Employees e ON e.OrganizationId=l.OrganizationId AND e.Id=l.EmployeeId AND e.UserId IS NOT NULL
                JOIN auth.Users u ON u.OrganizationId=e.OrganizationId AND u.Id=e.UserId AND u.Status='Active'
                WHERE l.OrganizationId=@Org AND l.RunId=@Run
                  AND NOT EXISTS(SELECT 1 FROM notify.PayslipEmailOutbox o WHERE o.OrganizationId=l.OrganizationId AND o.EventKey=CONCAT('payslip:',CONVERT(varchar(36),l.Id)));
            """, new { Org = organization, Run = run, Now = now }, transaction, commandTimeout: 15, cancellationToken: cancellationToken));
}

public sealed record PayslipEmailMessage(Guid DeliveryId, Guid RunLineId, string Recipient);

public interface IPayslipEmailSender
{
    Task SendAsync(PayslipEmailMessage message, CancellationToken cancellationToken);
}

public static class PayslipEmailTemplate
{
    public const string Subject = "Your SparklingGlam payslip is ready";
    public static string Body(string publicAppUrl, Guid lineId) =>
        "Your payslip is ready. Sign in to SparklingGlam HRMS to view or print it.\n\n" +
        publicAppUrl.TrimEnd('/') + "/app/payslips/" + lineId.ToString("D") +
        "\n\nThis email does not contain any pay amounts. Access is checked when you sign in.";
}

public sealed class SmtpPayslipEmailSender(IOptions<SmtpOptions> smtp, IOptions<LeaveNotificationOptions> notifications,
    IHostEnvironment environment) : IPayslipEmailSender
{
    public async Task SendAsync(PayslipEmailMessage delivery, CancellationToken cancellationToken)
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
        message.Subject = PayslipEmailTemplate.Subject;
        message.MessageId = $"payslip-{delivery.DeliveryId:N}@hrms.local";
        message.Body = new TextPart("plain") { Text = PayslipEmailTemplate.Body(notifications.Value.PublicAppUrl, delivery.RunLineId) };
        await client.SendAsync(message, timeout.Token);
        await client.DisconnectAsync(true, timeout.Token);
    }
}

/// <summary>At-least-once delivery with the same claim, lease and retry rules as the other email dispatchers.</summary>
public sealed class PayslipEmailDispatcher(SqlConnectionFactory connections, IOptions<AuthOptions> authentication,
    IPayslipEmailSender sender, TimeProvider clock, ILogger<PayslipEmailDispatcher> logger)
{
    public async Task<bool> DispatchOneAsync(CancellationToken cancellationToken)
    {
        var organization = authentication.Value.OrganizationId;
        var now = clock.GetUtcNow().UtcDateTime;
        var claimOwner = Guid.NewGuid().ToString("N");
        const int maximum = LeaveEmailDispatcher.MaximumAttempts;
        await using var connection = await connections.OpenAsync(cancellationToken);
        CommandDefinition Cmd(string sql, object? args) => new(sql, args, commandTimeout: 5, cancellationToken: cancellationToken);
        // The queue exists only after migration 0023.
        if (!await connection.ExecuteScalarAsync<bool>(Cmd("SELECT CONVERT(bit,CASE WHEN OBJECT_ID(N'notify.PayslipEmailOutbox') IS NULL THEN 0 ELSE 1 END);", null))) return false;
        await connection.ExecuteAsync(Cmd("""
            UPDATE notify.PayslipEmailOutbox SET Status='Failed',LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode='attempt-limit'
            WHERE OrganizationId=@Org AND AttemptCount>=@Maximum AND (Status='Pending' OR (Status='Processing' AND LeaseUntilUtc<=@Now));
            """, new { Org = organization, Maximum = maximum, Now = now }));
        var delivery = await connection.QuerySingleOrDefaultAsync<Delivery>(Cmd("""
            ;WITH candidate AS (
                SELECT TOP(1) Id,RunLineId,RecipientUserId,Status,AttemptCount,LeaseOwner,LeaseUntilUtc
                FROM notify.PayslipEmailOutbox WITH(UPDLOCK,READPAST,ROWLOCK)
                WHERE OrganizationId=@Org AND AttemptCount<@Maximum AND NextAttemptAtUtc<=@Now
                  AND (Status='Pending' OR (Status='Processing' AND LeaseUntilUtc<=@Now))
                ORDER BY CreatedAtUtc,Id
            )
            UPDATE candidate SET Status='Processing',AttemptCount=AttemptCount+1,LeaseOwner=@Owner,LeaseUntilUtc=DATEADD(second,60,@Now)
            OUTPUT inserted.Id,inserted.RunLineId,inserted.RecipientUserId,inserted.AttemptCount;
            """, new { Org = organization, Maximum = maximum, Now = now, Owner = claimOwner }));
        if (delivery is null) return false;

        var outcome = "Suppressed";
        string? failure = null;
        try
        {
            // Re-check after the claim: the run is still approved and the mailbox still belongs to this employee's active account.
            var recipient = await connection.QuerySingleOrDefaultAsync<Recipient>(Cmd("""
                SELECT u.Email,g.TimeZoneId,e.Status EmploymentStatus,e.JoiningDate,e.LeavingDate
                FROM payroll.RunLines l
                JOIN payroll.Runs r ON r.OrganizationId=l.OrganizationId AND r.Id=l.RunId AND r.Status='Approved'
                JOIN people.Employees e ON e.OrganizationId=l.OrganizationId AND e.Id=l.EmployeeId AND e.UserId=@Recipient
                JOIN auth.Users u ON u.OrganizationId=e.OrganizationId AND u.Id=e.UserId AND u.Status='Active' AND u.IsEmploymentEligible=1
                JOIN org.Organizations g ON g.Id=u.OrganizationId AND g.Status='Active'
                WHERE l.OrganizationId=@Org AND l.Id=@Line;
                """, new { Org = organization, Line = delivery.RunLineId, Recipient = delivery.RecipientUserId }));
            if (recipient is not null && EmploymentEligibility.IsEligible(clock.GetUtcNow().UtcDateTime, recipient.TimeZoneId, recipient.EmploymentStatus, recipient.JoiningDate, recipient.LeavingDate))
            {
                await sender.SendAsync(new(delivery.Id, delivery.RunLineId, recipient.Email), cancellationToken);
                outcome = "Sent";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            outcome = delivery.AttemptCount >= maximum ? "Failed" : "Pending";
            failure = "delivery-unavailable";
            logger.LogWarning("Payslip email delivery {Outcome}; category {Category}; attempt {Attempt}", outcome, failure, delivery.AttemptCount);
        }
        now = clock.GetUtcNow().UtcDateTime;
        await connection.ExecuteAsync(Cmd("""
            UPDATE notify.PayslipEmailOutbox SET Status=@Status,LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode=@Failure,
                SentAtUtc=CASE WHEN @Status='Sent' THEN @Now ELSE NULL END,NextAttemptAtUtc=DATEADD(second,@Delay,@Now)
            WHERE OrganizationId=@Org AND Id=@Id AND Status='Processing' AND LeaseOwner=@Owner;
            """, new { Org = organization, delivery.Id, Owner = claimOwner, Status = outcome, Failure = failure, Now = now, Delay = LeaveEmailDispatcher.RetryDelaySeconds(delivery.AttemptCount) }));
        return true;
    }

    private sealed class Delivery
    {
        public Guid Id { get; set; }
        public Guid RunLineId { get; set; }
        public Guid RecipientUserId { get; set; }
        public int AttemptCount { get; set; }
    }
    private sealed class Recipient
    {
        public string Email { get; set; } = "";
        public string TimeZoneId { get; set; } = "";
        public string? EmploymentStatus { get; set; }
        public DateTime? JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
    }
}
