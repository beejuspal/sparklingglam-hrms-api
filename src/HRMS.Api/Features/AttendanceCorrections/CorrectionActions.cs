using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Attendance;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Payroll;

namespace HRMS.Api.Features.AttendanceCorrections;

public sealed partial class CorrectionService
{
    public async Task<CorrectionItem> ReviseAsync(MeResponse me, Guid id, CorrectionRevision input, CancellationToken ct)
    {
        var reason = Text(input.Reason);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var row = await LockedAsync(c, tx, id, ct); RequireOwn(me, row); Check(row, input.Version);
        if (row.Status is not ("Pending" or "MoreInformationRequired")) throw PeopleFailure.Conflict("Only an open correction can be revised.");
        var employee = await EmployeeAsync(c, tx, row.EmployeeId, ct);
        var snapshot = await SnapshotAsync(c, tx, row.EmployeeId, row.WorkingDate, row.SessionId, ct);
        ValidateEarlyCheckout(row.Type, row.WorkingDate, employee, snapshot.Session, snapshot.Record);
        if (row.Type == "MissingFullDay" && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND EmployeeId=@Employee AND AttendanceRecordId=@Record;", new { Org, Employee = row.EmployeeId, Record = snapshot.Record?.Id }, tx, ct)) > 0)
            throw PeopleFailure.Conflict("This date already has attendance sessions; correct the affected session instead.");
        var proposed = Proposal(row.Type, row.SessionId, row.Type == "EarlyCheckOut" ? Instant(input.RequestedInUtc) : Instant(input.RequestedInUtc) ?? row.RequestedInUtc,
            row.Type == "EarlyCheckOut" ? Instant(input.RequestedOutUtc) : Instant(input.RequestedOutUtc) ?? row.RequestedOutUtc, snapshot.Session);
        if (row.Type == "EarlyCheckOut") proposed = (proposed.Start, Now);
        if (row.Type == "MissingCheckOut") proposed = (proposed.Start, MissedCheckOutEnd(row.WorkingDate, snapshot.Record!, snapshot.Session!));
        var schedule = snapshot.Record is null ? await schedules.ForDateAsync(c, tx, row.EmployeeId, row.WorkingDate, employee.TimeZoneId, ct) : null;
        var workingZone = snapshot.Record?.TimeZoneId ?? schedule!.TimeZoneId;
        ValidatePeriod(employee, row.WorkingDate, proposed.Start, proposed.End, workingZone: workingZone, scheduledEndUtc: snapshot.Record?.ScheduledEndUtc ?? schedule?.EndUtc);
        await ValidateWindowAsync(c, tx, row.EmployeeId, row.SessionId, proposed.Start, proposed.End, ct);
        Guid approver; Guid? assignment;
        if (row.IsDelegated)
        {
            if (row.AssignedApproverUserId == employee.UserId || !await ApproverEligibleAsync(c, tx, row.AssignedApproverUserId, LocalDate(Now, employee.TimeZoneId), ct))
                throw PeopleFailure.Conflict("The delegated approver is unavailable. HR must reassign this request.");
            approver = row.AssignedApproverUserId; assignment = null;
        }
        else
        {
            var resolved = await ResolveApproverAsync(c, tx, row.EmployeeId, employee.UserId, row.WorkingDate, employee.TimeZoneId, ct);
            approver = resolved.ApproverUserId; assignment = resolved.Id;
        }
        await c.ExecuteAsync(Cmd("""
            UPDATE attendance.CorrectionRequests SET RequestedInUtc=@Start,RequestedOutUtc=@End,Reason=@Reason,Status='Pending',IsOpen=1,
                AssignedApproverUserId=@Approver,ApproverAssignmentId=@Assignment,OriginalRecordId=@Record,OriginalRecordVersion=@RecordVersion,
                OriginalSessionVersion=@SessionVersion,OriginalValuesJson=@Original,Revision=Revision+1,Remarks=NULL,UpdatedAtUtc=@Now
            WHERE OrganizationId=@Org AND Id=@Id;
            """, new
        {
            Org,
            Id = id,
            Start = proposed.Start,
            End = proposed.End,
            Reason = reason,
            Approver = approver,
            Assignment = assignment,
            Record = snapshot.Record?.Id,
            RecordVersion = snapshot.Record?.Version,
            SessionVersion = snapshot.Session?.Version,
            Original = snapshot.Json,
            Now
        }, tx, ct));
        var result = (await FindAsync(c, id, tx, ct))!;
        await HistoryAsync(c, tx, id, me.Id, "Revised", reason, row.Item(), result.Item(), ct); await tx.CommitAsync(ct); return result.Item();
    }

    public async Task<CorrectionItem> ReassignAsync(MeResponse me, Guid id, CorrectionDelegation input, CancellationToken ct)
    {
        if (!Can(me, "attendance.correction.manage")) throw new PeopleFailure("forbidden", 403, "HR correction-management permission is required.");
        var remarks = Text(input.Remarks);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var row = await LockedAsync(c, tx, id, ct); Check(row, input.Version);
        if (row.Status is not ("Pending" or "MoreInformationRequired")) throw PeopleFailure.Conflict("Only an open correction can be reassigned.");
        var employee = await EmployeeAsync(c, tx, row.EmployeeId, ct);
        if (employee.UserId == input.ApproverUserId || !await ApproverEligibleAsync(c, tx, input.ApproverUserId, LocalDate(Now, employee.TimeZoneId), ct))
            throw PeopleFailure.Conflict("Choose an eligible authorized approver other than the employee.");
        await c.ExecuteAsync(Cmd("UPDATE attendance.CorrectionRequests SET AssignedApproverUserId=@Approver,ApproverAssignmentId=NULL,IsDelegated=1,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, Approver = input.ApproverUserId, Now }, tx, ct));
        var result = (await FindAsync(c, id, tx, ct))!;
        await HistoryAsync(c, tx, id, me.Id, "Reassigned", remarks, row.Item(), result.Item(), ct); await tx.CommitAsync(ct); return result.Item();
    }

    public async Task<CorrectionItem> CancelAsync(MeResponse me, Guid id, CorrectionDecision input, CancellationToken ct)
    {
        var remarks = Text(input.Remarks, false); var expected = Version(input.Version);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var row = await LockedAsync(c, tx, id, ct); RequireOwn(me, row);
        if (row.Status == "Cancelled" && row.DecisionByUserId == me.Id && row.FinalActionVersion?.AsSpan().SequenceEqual(expected) == true && row.Remarks == remarks)
        { await tx.CommitAsync(ct); return row.Item(); }
        Check(row, input.Version);
        if (row.Status is not ("Pending" or "MoreInformationRequired")) throw PeopleFailure.Conflict("Only an open correction can be cancelled.");
        await c.ExecuteAsync(Cmd("UPDATE attendance.CorrectionRequests SET Status='Cancelled',IsOpen=0,DecisionAtUtc=@Now,DecisionByUserId=@User,Remarks=@Remarks,FinalActionVersion=@Version,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id, User = me.Id, Remarks = remarks, Version = expected, Now }, tx, ct));
        var result = (await FindAsync(c, id, tx, ct))!;
        await HistoryAsync(c, tx, id, me.Id, "Cancelled", remarks, row.Item(), result.Item(), ct); await tx.CommitAsync(ct); return result.Item();
    }

    public async Task<CorrectionItem> DecideAsync(MeResponse me, Guid id, string action, CorrectionDecision input, CancellationToken ct)
    {
        if (action is not ("Approved" or "Rejected" or "MoreInformationRequired")) throw PeopleFailure.Invalid();
        var remarks = Text(input.Remarks, action != "Approved"); var expected = Version(input.Version);
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct);
        var row = await LockedAsync(c, tx, id, ct);
        var employee = await EmployeeAsync(c, tx, row.EmployeeId, ct);
        if (!Can(me, "attendance.correction.approve") || me.Id != row.AssignedApproverUserId || employee.UserId == me.Id || me.EmployeeId == row.EmployeeId)
            throw new PeopleFailure("forbidden", 403, "Only the assigned approver can decide this request; self-approval is forbidden.");
        if (row.Status == action && action is "Approved" or "Rejected" && row.DecisionByUserId == me.Id &&
            row.FinalActionVersion?.AsSpan().SequenceEqual(expected) == true && row.Remarks == remarks)
        { await tx.CommitAsync(ct); return row.Item(); }
        await RequireApproverAsync(c, tx, me, row, employee, ct);
        Check(row, input.Version);
        if (row.Status != "Pending") throw PeopleFailure.Conflict("This correction is not awaiting a decision.");
        if (action == "Approved" && await PayrollPeriodLock.IsLockedAsync(c, tx, Org, row.WorkingDate, row.WorkingDate, ct))
            throw new PeopleFailure("payroll_period_locked", 409, "Payroll for this date is already approved, so attendance can no longer be corrected.");
        Guid? appliedSession = null;
        object? attendanceBefore = null; object? attendanceAfter = null;
        if (action == "Approved")
        {
            if (row.Type == "EarlyCheckOut" && row.RequestedOutUtc is null)
                throw PeopleFailure.Conflict("This older early-checkout request has no proposed departure time. Request more information so the employee can resubmit it.");
            var snapshot = await SnapshotAsync(c, tx, row.EmployeeId, row.WorkingDate, row.SessionId, ct);
            var schedule = snapshot.Record is null ? await schedules.ForDateAsync(c, tx, row.EmployeeId, row.WorkingDate, employee.TimeZoneId, ct) : null;
            ValidatePeriod(employee, row.WorkingDate, row.RequestedInUtc, row.RequestedOutUtc, requireActive: false, enforceSubmissionDeadline: false, workingZone: snapshot.Record?.TimeZoneId ?? schedule!.TimeZoneId, scheduledEndUtc: snapshot.Record?.ScheduledEndUtc ?? schedule?.EndUtc);
            ValidateEarlyCheckout(row.Type, row.WorkingDate, employee, snapshot.Session, snapshot.Record);
            // Closing a session as a missed check-out changes its version but not its times, so a proposal
            // made against the same attendance values (for example a pending early checkout) stays valid.
            var unchanged = (Same(snapshot.Record?.Version, row.OriginalRecordVersion) && Same(snapshot.Session?.Version, row.OriginalSessionVersion)) ||
                (snapshot.Session?.MissedCheckOutAtUtc is not null && snapshot.Json == row.OriginalValuesJson);
            if (snapshot.Record?.Id != row.OriginalRecordId || !unchanged)
                throw PeopleFailure.Conflict("Attendance changed after this proposal. Request more information so the employee can review and revise against the current record.");
            await ValidateWindowAsync(c, tx, row.EmployeeId, row.SessionId, row.RequestedInUtc, row.RequestedOutUtc, ct);
            var record = snapshot.Record?.Id ?? Guid.NewGuid(); var session = row.SessionId ?? Guid.NewGuid();
            attendanceBefore = JsonSerializer.Deserialize<JsonElement>(snapshot.Json);
            // All approved proposals, including server-timed early checkout, apply attendance atomically.
            if (snapshot.Record is null)
                await c.ExecuteAsync(Cmd("""
                    INSERT attendance.AttendanceRecords(Id,OrganizationId,EmployeeId,WorkingDate,TimeZoneId,Classification,Completeness,ShiftRevisionId,ShiftName,ScheduledStartUtc,ScheduledEndUtc)
                    VALUES(@Record,@Org,@Employee,@Date,@Zone,'Unclassified',@Completeness,@Revision,@ShiftName,@Start,@End);
                    """, new { Org, Record = record, Employee = row.EmployeeId, Date = row.WorkingDate, Zone = schedule!.TimeZoneId, Revision = schedule.ShiftRevisionId, schedule.ShiftName, Start = schedule.StartUtc, End = schedule.EndUtc, Completeness = row.RequestedOutUtc.HasValue ? "Complete" : "Open" }, tx, ct));
            if (row.SessionId.HasValue)
            {
                await c.ExecuteAsync(Cmd("""
                    UPDATE attendance.AttendanceSessions SET CheckInAtUtc=@Start,CheckOutAtUtc=@End,MissedCheckOutAtUtc=CASE WHEN @End IS NULL THEN MissedCheckOutAtUtc END,Source='Correction',ApprovedSourceRequestId=@Request
                    WHERE OrganizationId=@Org AND Id=@Session AND EmployeeId=@Employee;
                    UPDATE attendance.AttendanceBreaks SET EndAtUtc=@End WHERE OrganizationId=@Org AND AttendanceSessionId=@Session AND EndAtUtc IS NULL AND @End IS NOT NULL;
                    """, new { Org, Session = session, Employee = row.EmployeeId, Start = row.RequestedInUtc, End = row.RequestedOutUtc, Request = id }, tx, ct));
            }
            else
                await c.ExecuteAsync(Cmd("""
                    INSERT attendance.AttendanceSessions(Id,OrganizationId,AttendanceRecordId,EmployeeId,CheckInAtUtc,CheckOutAtUtc,Source,ApprovedSourceRequestId)
                    VALUES(@Session,@Org,@Record,@Employee,@Start,@End,'Correction',@Request);
                    """, new { Org, Session = session, Record = record, Employee = row.EmployeeId, Start = row.RequestedInUtc, End = row.RequestedOutUtc, Request = id }, tx, ct));
            await c.ExecuteAsync(Cmd($"""
                UPDATE attendance.AttendanceRecords SET Completeness={AttendanceScheduleResolver.CompletenessSql},
                    UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Record;
                INSERT attendance.AttendanceAuditLogs(Id,OrganizationId,EmployeeId,ActorUserId,Action,AttendanceRecordId,CreatedAtUtc)
                    VALUES(NEWID(),@Org,@Employee,@Actor,'CorrectionApproved',@Record,@Now);
                """, new { Org, Record = record, Employee = row.EmployeeId, Actor = me.Id, Now }, tx, ct));
            appliedSession = session;
            var appliedSnapshot = await SnapshotAsync(c, tx, row.EmployeeId, row.WorkingDate, session, ct);
            attendanceAfter = JsonSerializer.Deserialize<JsonElement>(appliedSnapshot.Json);
        }
        await c.ExecuteAsync(Cmd("""
            UPDATE attendance.CorrectionRequests SET Status=@Status,IsOpen=@Open,AppliedSessionId=@Applied,Remarks=@Remarks,
                DecisionAtUtc=CASE WHEN @Open=0 THEN @Now ELSE NULL END,DecisionByUserId=CASE WHEN @Open=0 THEN @Actor ELSE NULL END,
                FinalActionVersion=CASE WHEN @Open=0 THEN @Version ELSE NULL END,UpdatedAtUtc=@Now WHERE OrganizationId=@Org AND Id=@Id;
            """, new { Org, Id = id, Status = action, Open = action == "MoreInformationRequired", Applied = appliedSession, Remarks = remarks, Actor = me.Id, Version = expected, Now }, tx, ct));
        var result = (await FindAsync(c, id, tx, ct))!;
        await HistoryAsync(c, tx, id, me.Id, action, remarks, attendanceBefore ?? row.Item(), attendanceAfter ?? result.Item(), ct);
        await tx.CommitAsync(ct); return result.Item();
    }
    private static bool Same(byte[]? left, byte[]? right) => left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);
}
