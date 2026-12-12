using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Payroll;

namespace HRMS.Api.Features.Leave;

public sealed partial class SimpleLeaveService
{
    public async Task<LeaveRequestItem> DecideAsync(MeResponse me, Guid id, string action, LeaveDecisionInput input, CancellationToken ct)
    {
        if (action is not ("Approve" or "Reject" or "Cancel")) throw PeopleFailure.Invalid();
        var remarks = Text(input.Remarks, required: action == "Reject"); var expected = Version(input.Version);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        await LockRequestOwnerAsync(c, tx, id, ct);
        var row = await FindAsync(c, tx, id, ct);
        // Employees cancel their own pending requests. An administrator cancels someone else's approved leave.
        var cancelApproved = false;
        if (action == "Cancel")
        {
            cancelApproved = me.EmployeeId != row.EmployeeId && Can(me, "leave.request.approve") && Can(me, "leave.request.manage");
            if (cancelApproved)
            {
                await RequireReviewAsync(c, tx, me, row.EmployeeId, ct);
                _ = Text(input.Remarks, required: true);
            }
            else
            {
                Require(me, "leave.request.create");
                if (me.EmployeeId != row.EmployeeId || (await EmployeeAsync(c, tx, row.EmployeeId, ct))?.UserId != me.Id) throw PeopleFailure.Missing();
            }
        }
        else await RequireReviewAsync(c, tx, me, row.EmployeeId, ct);
        var target = action switch { "Approve" => "Approved", "Reject" => "Rejected", _ => "Cancelled" };
        if (row.Status == target && row.LastAction == action && row.DecisionByUserId == me.Id && row.FinalActionVersion?.AsSpan().SequenceEqual(expected) == true && row.Remarks == remarks)
        { await tx.CommitAsync(ct); return row.Item(); }
        Check(row.Version, input.Version);
        if (cancelApproved && row.Status != "Approved") throw PeopleFailure.Conflict("Only approved leave can be cancelled here. Reject a pending request instead.");
        if (!cancelApproved && row.Status != "Pending") throw PeopleFailure.Conflict("Only pending leave can be approved, rejected or cancelled.");
        if ((action == "Approve" || cancelApproved) && await PayrollPeriodLock.IsLockedAsync(c, tx, Org, Date(row.Item().StartDate), Date(row.Item().EndDate), ct))
            throw new PeopleFailure("payroll_period_locked", 409, "Payroll for these dates is already approved, so this leave can no longer be changed.");
        await c.ExecuteAsync(Cmd("UPDATE [leave].SimpleRequests SET Status=@Status,DecisionAtUtc=@Now,DecisionByUserId=@User,Remarks=@Remarks,FinalActionVersion=@Version,LastAction=@Action,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, Status = target, User = me.Id, Remarks = remarks, Version = expected, Action = action, Now }, tx, ct));
        if (action is "Reject" or "Cancel") await c.ExecuteAsync(Cmd("UPDATE [leave].SimpleRequestDays SET IsBlocking=0 WHERE OrganizationId=@Org AND RequestId=@Id;", new { Org, Id = id }, tx, ct));
        // Rejection/cancellation release the dates and, because balances count only Pending and Approved, the days. Clock records are untouched.
        await HistoryAsync(c, tx, id, me.Id, action, remarks, ct);
        var owner = (await EmployeeAsync(c, tx, row.EmployeeId, ct))?.UserId;
        if (owner.HasValue) await notifications.QueueAsync(c, tx, Org, id, owner.Value, $"simple:{id:N}:{action}", ct);
        var result = (await FindAsync(c, tx, id, ct)).Item(); await tx.CommitAsync(ct); return result;
    }

    public async Task<LeaveDeliveryItem[]> DeliveriesAsync(MeResponse me, Guid request, CancellationToken ct)
    {
        Require(me, "leave.request.manage");
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var row = await FindAsync(c, tx, request, ct); await RequireReadAsync(c, tx, me, row.EmployeeId, ct);
        var rows = (await c.QueryAsync<LeaveDeliveryItem>(Cmd("SELECT Id,Status,AttemptCount,SafeFailureCode,SentAtUtc FROM notify.SimpleLeaveEmailOutbox WHERE OrganizationId=@Org AND LeaveRequestId=@Request ORDER BY CreatedAtUtc,Id;", new { Org, Request = request }, tx, ct))).Select(item => item with { SentAtUtc = item.SentAtUtc is { } sent ? DateTime.SpecifyKind(sent, DateTimeKind.Utc) : null }).ToArray();
        await tx.CommitAsync(ct); return rows;
    }
    public async Task<int> RetryNotificationsAsync(MeResponse me, Guid request, LeaveDecisionInput input, CancellationToken ct)
    {
        Require(me, "leave.request.manage"); var reason = Text(input.Remarks);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var row = await FindAsync(c, tx, request, ct); await RequireReadAsync(c, tx, me, row.EmployeeId, ct); Check(row.Version, input.Version);
        var count = await c.ExecuteAsync(Cmd("UPDATE notify.SimpleLeaveEmailOutbox SET Status='Pending',AttemptCount=0,NextAttemptAtUtc=@Now,SafeFailureCode=NULL,LeaseOwner=NULL,LeaseUntilUtc=NULL,SentAtUtc=NULL WHERE OrganizationId=@Org AND LeaveRequestId=@Request AND Status='Failed';", new { Org, Request = request, Now }, tx, ct));
        if (count > 0) await HistoryAsync(c, tx, request, me.Id, "NotificationRetried", reason, ct);
        await tx.CommitAsync(ct); return count;
    }
}
