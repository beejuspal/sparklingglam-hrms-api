using System.Data.Common;
using Dapper;
using Microsoft.Data.SqlClient;

namespace HRMS.Infrastructure.LeaveNotifications;

/// <summary>Queue inside the domain transaction. Event keys are stable per transition; each recipient is deduplicated.</summary>
public sealed class LeaveNotificationOutbox(TimeProvider clock)
{
    public async Task QueueAsync(SqlConnection connection, DbTransaction transaction, Guid organization, Guid request,
        Guid recipient, string eventKey, CancellationToken cancellationToken)
    {
        if (organization == Guid.Empty || request == Guid.Empty || recipient == Guid.Empty || string.IsNullOrWhiteSpace(eventKey) ||
            eventKey.Length > 120 || eventKey.Any(character => !char.IsAscii(character) || char.IsControl(character))) throw new ArgumentException("A stable notification event identity is required.");
        // A transition may notify both an employee and an approver without either suppressing the other.
        var key = eventKey + ":" + recipient.ToString("N");
        await connection.ExecuteAsync(new CommandDefinition("""
            IF NOT EXISTS(SELECT 1 FROM notify.SimpleLeaveEmailOutbox WITH(UPDLOCK,HOLDLOCK) WHERE OrganizationId=@Org AND EventKey=@Key)
                INSERT notify.SimpleLeaveEmailOutbox(Id,OrganizationId,LeaveRequestId,RecipientUserId,EventKey,Status,NextAttemptAtUtc,CreatedAtUtc)
                VALUES(NEWID(),@Org,@Request,@Recipient,@Key,'Pending',@Now,@Now);
            """, new { Org = organization, Request = request, Recipient = recipient, Key = key, Now = clock.GetUtcNow().UtcDateTime },
            transaction, commandTimeout: 10, cancellationToken: cancellationToken));
    }
}
