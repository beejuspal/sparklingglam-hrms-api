using Dapper;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HRMS.Infrastructure.AuthDelivery;

public sealed class AuthEmailDispatcher(SqlConnectionFactory connections, AuthCrypto crypto,
    IOptions<AuthOptions> options, IAuthEmailSender sender, TimeProvider clock, ILogger<AuthEmailDispatcher>? logger = null)
{
    private readonly string owner = Guid.NewGuid().ToString("N");

    public async Task<bool> DispatchOneAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken);
        var now = clock.GetUtcNow().UtcDateTime;
        var organization = options.Value.OrganizationId;
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE d SET Status=CASE WHEN d.ExpiresAtUtc<=@Now THEN 'Expired'
                WHEN d.AttemptCount>=3 AND (d.LeaseUntilUtc IS NULL OR d.LeaseUntilUtc<=@Now) THEN 'Failed' ELSE 'Cancelled' END,
                EncryptedPayload=NULL, LeaseUntilUtc=NULL, LeaseOwner=NULL
            FROM auth.AuthEmailDispatches d
            JOIN auth.LoginOtps o ON o.Id=d.LoginOtpId AND o.OrganizationId=d.OrganizationId
            WHERE d.OrganizationId=@Organization AND d.Status IN ('Pending','Leased') AND
                (d.ExpiresAtUtc<=@Now OR o.Status<>'Active' OR
                 (d.AttemptCount>=3 AND (d.LeaseUntilUtc IS NULL OR d.LeaseUntilUtc<=@Now)));
            """, new { Now = now, Organization = organization }, commandTimeout: 5, cancellationToken: cancellationToken));
        var delivery = await connection.QuerySingleOrDefaultAsync<Delivery>(new CommandDefinition("""
            ;WITH candidate AS (
                SELECT TOP (1) d.* FROM auth.AuthEmailDispatches d WITH (UPDLOCK,READPAST,ROWLOCK)
                WHERE d.OrganizationId=@Organization AND d.ExpiresAtUtc>@Now AND d.AttemptCount<3
                    AND d.NextAttemptAtUtc<=@Now AND
                    (d.Status='Pending' OR (d.Status='Leased' AND d.LeaseUntilUtc<=@Now))
                ORDER BY d.CreatedAtUtc,d.Id
            )
            UPDATE candidate SET Status='Leased', LeaseOwner=@Owner, LeaseUntilUtc=DATEADD(second,30,@Now), AttemptCount=AttemptCount+1
            OUTPUT inserted.Id,inserted.LoginOtpId,inserted.EncryptedPayload,inserted.EncryptionKeyVersion,inserted.ExpiresAtUtc,inserted.AttemptCount;
            """, new { Now = now, Organization = organization, Owner = owner }, commandTimeout: 5, cancellationToken: cancellationToken));
        if (delivery is null) return false;

        string outcome;
        string? failure = null;
        try
        {
            var payload = crypto.DecryptEmail(delivery.EncryptedPayload, delivery.EncryptionKeyVersion);
            var recipient = await connection.QuerySingleOrDefaultAsync<RecipientEligibility>(new CommandDefinition("""
                SELECT u.EmployeeId,g.TimeZoneId,e.Status AS EmploymentStatus,e.JoiningDate,e.LeavingDate
                FROM auth.LoginOtps o JOIN auth.Users u ON u.Id=o.UserId AND u.OrganizationId=o.OrganizationId
                JOIN org.Organizations g ON g.Id=o.OrganizationId AND g.Status='Active'
                LEFT JOIN people.Employees e ON e.OrganizationId=u.OrganizationId AND e.Id=u.EmployeeId AND e.UserId=u.Id
                WHERE o.Id=@Challenge AND o.OrganizationId=@Organization AND o.Status='Active' AND o.ExpiresAtUtc>@Now
                  AND u.Status='Active' AND u.IsEmploymentEligible=1 AND u.Email=@Recipient;
                """, new { Challenge = delivery.LoginOtpId, Organization = organization, Now = clock.GetUtcNow().UtcDateTime, payload.Recipient },
                commandTimeout: 5, cancellationToken: cancellationToken));
            if (recipient is null || (recipient.EmployeeId is not null && !EmploymentEligibility.IsEligible(clock.GetUtcNow().UtcDateTime,
                recipient.TimeZoneId, recipient.EmploymentStatus, recipient.JoiningDate, recipient.LeavingDate)) ||
                payload.ChallengeId != delivery.LoginOtpId || payload.ExpiresAtUtc <= clock.GetUtcNow().UtcDateTime)
                outcome = "Cancelled";
            else
            {
                await sender.SendAsync(payload, cancellationToken);
                outcome = "Sent";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            outcome = "Failed";
            failure = "payload-invalid";
        }
        catch (Exception)
        {
            outcome = delivery.AttemptCount >= 3 ? "Failed" : "Pending";
            failure = "smtp-unavailable";
        }
        now = clock.GetUtcNow().UtcDateTime;
        if (outcome == "Pending" && delivery.ExpiresAtUtc <= now) outcome = "Expired";
        if (failure is not null) logger?.LogWarning("OTP delivery {Outcome}; category {Category}; attempt {Attempt}.", outcome, failure, delivery.AttemptCount);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE auth.AuthEmailDispatches SET Status=@Status,
                EncryptedPayload=CASE WHEN @Status='Pending' THEN EncryptedPayload ELSE NULL END,
                SentAtUtc=CASE WHEN @Status='Sent' THEN @Now ELSE NULL END,
                NextAttemptAtUtc=DATEADD(second,@Backoff,@Now),LeaseOwner=NULL,LeaseUntilUtc=NULL,SafeFailureCode=@Failure
            WHERE Id=@Id AND OrganizationId=@Organization AND Status='Leased' AND LeaseOwner=@Owner;
            """, new { delivery.Id, Organization = organization, Status = outcome, Now = now, Backoff = Math.Min(5 * delivery.AttemptCount, 15), Owner = owner, Failure = failure },
            commandTimeout: 5, cancellationToken: cancellationToken));
        return true;
    }

    private sealed record Delivery(Guid Id, Guid LoginOtpId, byte[] EncryptedPayload, string EncryptionKeyVersion, DateTime ExpiresAtUtc, int AttemptCount);
    private sealed class RecipientEligibility
    {
        public Guid? EmployeeId { get; set; }
        public string TimeZoneId { get; set; } = "";
        public string? EmploymentStatus { get; set; }
        public DateTime? JoiningDate { get; set; }
        public DateTime? LeavingDate { get; set; }
    }
}
