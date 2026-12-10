using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.Attendance;
using HRMS.Api.Features.AttendanceCorrections;
using HRMS.Api.Features.Authentication;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

public sealed class AttendanceCorrectionTests
{
    private const string Route = "/api/v1/attendance-corrections";
    private static string Iso(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);
    private static DateTime Day => DateTime.UtcNow.Date.AddDays(-1);
    private static CorrectionInput Proposal(Guid? session = null, string type = "MissingFullDay", DateTime? date = null) =>
        new((date ?? Day).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), session, type, Iso((date ?? Day).AddHours(3)), Iso((date ?? Day).AddHours(6)), "The recorded attendance needs correction.");
    private static async Task<CorrectionItem> CreateAsync(Context ctx, CorrectionInput? input = null)
    {
        using var response = await ctx.Data.Browser.PostAsync(Route, input ?? Proposal());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CorrectionItem>())!;
    }
    private static async Task<CorrectionItem> ActionAsync(TestBrowser browser, Guid request, string action, object body)
    {
        using var response = await browser.PostAsync($"{Route}/{request}/{action}", body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CorrectionItem>())!;
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SubmissionDoesNotChangeAttendanceAndIdenticalApprovalReplayHasExactlyOneEffect()
    {
        await using var ctx = await Context.CreateAsync();
        var request = await CreateAsync(ctx);
        Assert.Equal(0, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
        var decision = new CorrectionDecision(request.Version, "Verified against the submitted evidence.");
        var approved = await ActionAsync(ctx.Approver, request.Id, "approve", decision);
        Assert.Equal("Approved", approved.Status);
        Assert.NotNull(approved.AppliedSessionId);
        await ctx.Data.ExecuteAsync("UPDATE people.ApprovalAssignments SET EffectiveTo=@Date WHERE OrganizationId=@Org;", new { Date = Day });
        var replay = await ActionAsync(ctx.Approver, request.Id, "approve", decision);
        Assert.Equal(approved.Version, replay.Version);
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND Source='Correction';"));
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.CorrectionHistory WHERE OrganizationId=@Org AND Action='Approved';"));
        Assert.Equal("Unclassified", await ctx.Data.ScalarAsync<string>("SELECT Classification FROM attendance.AttendanceRecords WHERE OrganizationId=@Org;"));
        using var detailResponse = await ctx.Approver.GetAsync($"{Route}/{request.Id}");
        var detail = (await detailResponse.Content.ReadFromJsonAsync<CorrectionDetail>())!;
        Assert.Equal(2, detail.History.Length);
        Assert.All(detail.History, item => Assert.Equal(DateTimeKind.Utc, item.CreatedAtUtc.Kind));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task CompetingApprovalAndRejectionCommitOneDecisionAndAtMostOneAttendanceEffect()
    {
        await using var ctx = await Context.CreateAsync();
        var request = await CreateAsync(ctx); using var other = ctx.Approver.Clone();
        var results = await Task.WhenAll(ctx.Approver.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version, "Approved.")),
            other.PostAsync($"{Route}/{request.Id}/reject", new CorrectionDecision(request.Version, "Rejected.")));
        try
        {
            Assert.Equal(1, results.Count(item => item.StatusCode == HttpStatusCode.OK));
            Assert.Equal(1, results.Count(item => item.StatusCode == HttpStatusCode.Conflict));
            var status = await ctx.Data.ScalarAsync<string>("SELECT Status FROM attendance.CorrectionRequests WHERE OrganizationId=@Org AND Id=@Id;", new { request.Id });
            Assert.Contains(status, new[] { "Approved", "Rejected" });
            Assert.Equal(status == "Approved" ? 1 : 0, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
            Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.CorrectionHistory WHERE OrganizationId=@Org AND Action IN ('Approved','Rejected');"));
        }
        finally { foreach (var response in results) response.Dispose(); }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SelfApprovalAndCrossOrganizationReadsRemainDeniedEvenWithAdministrativePermission()
    {
        await using var ctx = await Context.CreateAsync(); await using var other = await Context.CreateAsync();
        var request = await CreateAsync(ctx);
        using var foreign = await other.Approver.GetAsync($"{Route}/{request.Id}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        await ctx.Data.ExecuteAsync("INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@User,@Role); UPDATE attendance.CorrectionRequests SET AssignedApproverUserId=@User,IsDelegated=1,ApproverAssignmentId=NULL WHERE OrganizationId=@Org AND Id=@Request;", new { User = ctx.Data.UserId, Role = ctx.AuthorityRole, Request = request.Id });
        request = (await (await ctx.Data.Browser.GetAsync($"{Route}/{request.Id}")).Content.ReadFromJsonAsync<CorrectionDetail>())!.Request;
        using var self = await ctx.Data.Browser.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version, "I approve myself."));
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.Equal(0, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ChangedAttendanceBlocksApprovalUntilAnAuditedRevisionRefreshesTheSnapshot()
    {
        await using var ctx = await Context.CreateAsync();
        var session = await ctx.SeedSessionAsync();
        var input = Proposal(session, "IncorrectCheckOut") with { RequestedOutUtc = Iso(Day.AddHours(7)) };
        var request = await CreateAsync(ctx, input);
        await ctx.Data.ExecuteAsync("UPDATE attendance.AttendanceRecords SET UpdatedAtUtc=SYSUTCDATETIME() WHERE OrganizationId=@Org;");
        using var stale = await ctx.Approver.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var more = await ActionAsync(ctx.Approver, request.Id, "more-information", new CorrectionDecision(request.Version, "Review the current record and confirm the proposed end."));
        var revised = await ActionAsync(ctx.Data.Browser, request.Id, "revise", new CorrectionRevision(more.Version, "I reviewed the current attendance and confirm the correction.", input.RequestedInUtc, input.RequestedOutUtc));
        Assert.Equal(2, revised.Revision);
        var approved = await ActionAsync(ctx.Approver, request.Id, "approve", new CorrectionDecision(revised.Version));
        Assert.Equal("Approved", approved.Status);
        Assert.Equal(Day.AddHours(7), await ctx.Data.ScalarAsync<DateTime>("SELECT CheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND Id=@Session;", new { Session = session }));
        using var detail = await ctx.Approver.GetAsync($"{Route}/{request.Id}");
        Assert.Contains("Z", (await detail.Content.ReadFromJsonAsync<CorrectionDetail>())!.OriginalValuesJson);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OverlapBreakBoundsSubmissionDeadlineAndSessionDurationAreValidatedBeforeMutation()
    {
        await using var ctx = await Context.CreateAsync(); var session = await ctx.SeedSessionAsync();
        await ctx.Data.ExecuteAsync("INSERT attendance.AttendanceBreaks(Id,OrganizationId,AttendanceSessionId,StartAtUtc,EndAtUtc) VALUES(NEWID(),@Org,@Session,@Start,@End);", new { Session = session, Start = Day.AddHours(4), End = Day.AddHours(4.5) });
        var invalid = new[]
        {
            Proposal(null, "MissingCheckIn") with { RequestedInUtc = Iso(Day.AddHours(5)), RequestedOutUtc = Iso(Day.AddHours(7)) },
            Proposal(session, "IncorrectCheckOut") with { RequestedOutUtc = Iso(Day.AddHours(4.25)) },
            Proposal(null, "MissingFullDay", Day.AddDays(-8)),
            Proposal(null, "MissingFullDay", Day.AddDays(-2)) with { RequestedOutUtc = Iso(Day.AddDays(-1).AddHours(4)) }
        };
        foreach (var input in invalid)
        {
            using var response = await ctx.Data.Browser.PostAsync(Route, input);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        }
        using var noOffset = await ctx.Data.Browser.PostAsync(Route, Proposal() with { RequestedInUtc = Day.AddHours(3).ToString("s", CultureInfo.InvariantCulture) });
        Assert.Equal(HttpStatusCode.BadRequest, noOffset.StatusCode);
        Assert.Equal(0, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.CorrectionRequests WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ChangedTemplateFailsClosedAndHrCanExplicitlyDelegateToAnotherEligibleApprover()
    {
        await using var ctx = await Context.CreateAsync(); var request = await CreateAsync(ctx);
        var (replacement, email) = await ctx.AddApproverAsync(); using var newBrowser = await ctx.LoginAsync(email);
        await ctx.Data.ExecuteAsync("UPDATE people.ApprovalAssignments SET EffectiveTo=@Date WHERE OrganizationId=@Org;", new { Date = Day });
        using var oldAssignment = await ctx.Approver.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version));
        Assert.Equal(HttpStatusCode.Conflict, oldAssignment.StatusCode);
        using var selfDelegate = await ctx.Approver.PostAsync($"{Route}/{request.Id}/reassign", new CorrectionDelegation(request.Version, ctx.Data.UserId, "Invalid self delegation."));
        Assert.Equal(HttpStatusCode.Conflict, selfDelegate.StatusCode);
        var delegated = await ActionAsync(ctx.Approver, request.Id, "reassign", new CorrectionDelegation(request.Version, replacement, "Original approver unavailable; delegated to another authorized reviewer."));
        Assert.True(delegated.IsDelegated);
        using var previous = await ctx.Approver.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(delegated.Version));
        Assert.Equal(HttpStatusCode.Forbidden, previous.StatusCode);
        var result = await ActionAsync(newBrowser, request.Id, "approve", new CorrectionDecision(delegated.Version));
        Assert.Equal("Approved", result.Status);
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.CorrectionHistory WHERE OrganizationId=@Org AND Action='Reassigned';"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task DuplicateOpenIssueIsRejectedAndOwnCancellationPreservesAttendanceAndAudit()
    {
        await using var ctx = await Context.CreateAsync(); var request = await CreateAsync(ctx);
        using var duplicate = await ctx.Data.Browser.PostAsync(Route, Proposal());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var cancelled = await ActionAsync(ctx.Data.Browser, request.Id, "cancel", new CorrectionDecision(request.Version, "No longer needed."));
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Equal(0, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.CorrectionHistory WHERE OrganizationId=@Org AND Action='Cancelled';"));
        _ = await CreateAsync(ctx);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task TimelySubmittedHistoricalRequestCanBeApprovedAfterDeadlineAndSubjectOffboarding()
    {
        var correctionClock = new MutableClock(DateTimeOffset.UtcNow);
        await using var ctx = await Context.CreateAsync(correctionClock); var request = await CreateAsync(ctx);
        await ctx.Data.ExecuteAsync("UPDATE people.Employees SET Status='Inactive',LeavingDate=@Left WHERE OrganizationId=@Org AND Id=@Employee; UPDATE auth.Users SET Status='Inactive',IsEmploymentEligible=0 WHERE OrganizationId=@Org AND Id=@User;", new { Left = Day, Employee = ctx.Employee, User = ctx.Data.UserId });
        correctionClock.Set(correctionClock.GetUtcNow().AddDays(10));
        var approved = await ActionAsync(ctx.Approver, request.Id, "approve", new CorrectionDecision(request.Version));
        Assert.Equal("Approved", approved.Status);
        Assert.Equal(correctionClock.GetUtcNow().UtcDateTime, approved.DecisionAtUtc);
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task DatabaseConstraintsRejectCrossEmployeeRequestAndAppliedSessionLineage()
    {
        await using var ctx = await Context.CreateAsync(); var request = await CreateAsync(ctx);
        var other = Guid.NewGuid(); var record = Guid.NewGuid(); var session = Guid.NewGuid();
        await ctx.Data.ExecuteAsync("""
            INSERT people.Employees(Id,OrganizationId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status) VALUES(@Other,@Org,@Code,'Other','Person','other@example.invalid','2000-01-01','Active');
            INSERT attendance.AttendanceRecords(Id,OrganizationId,EmployeeId,WorkingDate,TimeZoneId,Classification,Completeness) VALUES(@Record,@Org,@Other,@Date,'Asia/Kathmandu','Unclassified','Complete');
            INSERT attendance.AttendanceSessions(Id,OrganizationId,AttendanceRecordId,EmployeeId,CheckInAtUtc,CheckOutAtUtc,Source) VALUES(@Session,@Org,@Record,@Other,@Start,@End,'SelfService');
            """, new { Other = other, Code = other.ToString("N"), Record = record, Session = session, Date = Day, Start = Day.AddHours(3), End = Day.AddHours(6) });
        var badRequest = await Assert.ThrowsAsync<SqlException>(() => ctx.Data.ExecuteAsync("UPDATE attendance.CorrectionRequests SET SessionId=@Session WHERE OrganizationId=@Org AND Id=@Request;", new { Session = session, Request = request.Id }));
        Assert.Equal(547, badRequest.Number);
        var badEffect = await Assert.ThrowsAsync<SqlException>(() => ctx.Data.ExecuteAsync("UPDATE attendance.AttendanceSessions SET ApprovedSourceRequestId=@Request WHERE OrganizationId=@Org AND Id=@Session;", new { Session = session, Request = request.Id }));
        Assert.Equal(547, badEffect.Number);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task EarlyCheckoutApprovalClosesAtSubmissionTimeExactlyOnceAndBlocksRecheckIn()
    {
        var clock = new MutableClock(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(4), TimeSpan.Zero));
        await using var ctx = await Context.CreateAsync(clock);
        using var checkIn = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
        var attendance = (await checkIn.Content.ReadFromJsonAsync<AttendanceItem>())!;
        var session = Assert.Single(attendance.Sessions);
        clock.Set(clock.GetUtcNow().AddMinutes(1));
        var departure = clock.GetUtcNow().UtcDateTime;
        var input = new CorrectionInput(attendance.WorkingDate, session.Id, "EarlyCheckOut", null, null, "Medical appointment requires leaving early.");
        using var noReason = await ctx.Data.Browser.PostAsync(Route, input with { Reason = " " });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        using var forged = await ctx.Data.Browser.PostAsync(Route, input with { RequestedOutUtc = Iso(departure.AddMinutes(-1)) });
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var request = await CreateAsync(ctx, input);
        Assert.Equal(departure, request.RequestedOutUtc);
        clock.Set(clock.GetUtcNow().AddMinutes(5));
        using var pending = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-out", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, pending.StatusCode);
        using var pendingCurrent = await ctx.Data.Browser.GetAsync("/api/v1/attendance/current");
        var pendingState = (await pendingCurrent.Content.ReadFromJsonAsync<AttendanceCurrent>())!;
        Assert.Equal(request.Id, pendingState.EarlyCheckoutRequest!.Id);
        Assert.Equal("Pending", pendingState.EarlyCheckoutRequest.Status);
        Assert.Equal(departure, pendingState.EarlyCheckoutRequest.RequestedOutUtc);
        using var unassigned = await ctx.Data.Browser.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version));
        Assert.Equal(HttpStatusCode.Forbidden, unassigned.StatusCode);
        var decision = new CorrectionDecision(request.Version);
        var approved = await ActionAsync(ctx.Approver, request.Id, "approve", decision);
        Assert.Equal(session.Id, approved.AppliedSessionId);
        var replay = await ActionAsync(ctx.Approver, request.Id, "approve", decision);
        Assert.Equal(approved.Version, replay.Version);
        Assert.Equal(departure, await ctx.Data.ScalarAsync<DateTime>("SELECT CheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND Id=@Session;", new { Session = session.Id }));
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.CorrectionHistory WHERE OrganizationId=@Org AND Action='Approved';"));
        using var current = await ctx.Data.Browser.GetAsync("/api/v1/attendance/current");
        var closed = (await current.Content.ReadFromJsonAsync<AttendanceCurrent>())!;
        Assert.Null(closed.OpenSessionId); Assert.False(closed.CanCheckIn); Assert.False(closed.CanCheckOut);
        Assert.Equal("Complete", closed.Record!.Completeness);
        using var second = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ChangedSessionBlocksEarlyApprovalAndRejectionLeavesAttendanceOpen()
    {
        var clock = new MutableClock(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(4), TimeSpan.Zero));
        await using var ctx = await Context.CreateAsync(clock);
        using var opened = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        var attendance = (await opened.Content.ReadFromJsonAsync<AttendanceItem>())!;
        var session = Assert.Single(attendance.Sessions);
        clock.Set(clock.GetUtcNow().AddMinutes(1));
        var input = new CorrectionInput(attendance.WorkingDate, session.Id, "EarlyCheckOut", null, null, "Personal emergency.");
        var request = await CreateAsync(ctx, input);
        await ctx.Data.ExecuteAsync("UPDATE attendance.AttendanceSessions SET CheckInAtUtc=DATEADD(SECOND,1,CheckInAtUtc) WHERE OrganizationId=@Org AND Id=@Session;", new { Session = session.Id });
        using var stale = await ctx.Approver.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var more = await ActionAsync(ctx.Approver, request.Id, "more-information", new CorrectionDecision(request.Version, "Please confirm your reason against the updated session."));
        clock.Set(clock.GetUtcNow().AddMinutes(1));
        var revised = await ActionAsync(ctx.Data.Browser, request.Id, "revise", new CorrectionRevision(more.Version, "I confirm the emergency and request departure now.", null, null));
        Assert.Equal(clock.GetUtcNow().UtcDateTime, revised.RequestedOutUtc);
        Assert.Equal(session.CheckInAtUtc.AddSeconds(1), revised.RequestedInUtc);
        await ActionAsync(ctx.Approver, request.Id, "reject", new CorrectionDecision(revised.Version, "Please remain in the office."));
        using var rejected = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-out", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(1, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND CheckOutAtUtc IS NULL;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task LegacyEarlyRequestNeedsAuditedRevisionBeforeApprovalCanRecordDeparture()
    {
        var clock = new MutableClock(new DateTimeOffset(DateTime.UtcNow.Date.AddHours(4), TimeSpan.Zero));
        await using var ctx = await Context.CreateAsync(clock);
        using var opened = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        var attendance = (await opened.Content.ReadFromJsonAsync<AttendanceItem>())!;
        var session = Assert.Single(attendance.Sessions);
        clock.Set(clock.GetUtcNow().AddMinutes(1));
        var request = await CreateAsync(ctx, new(attendance.WorkingDate, session.Id, "EarlyCheckOut", null, null, "Need to leave early."));
        await ctx.Data.ExecuteAsync("UPDATE attendance.CorrectionRequests SET RequestedOutUtc=NULL WHERE OrganizationId=@Org AND Id=@Id;", new { request.Id });
        using var detail = await ctx.Approver.GetAsync($"{Route}/{request.Id}");
        request = (await detail.Content.ReadFromJsonAsync<CorrectionDetail>())!.Request;
        using var old = await ctx.Approver.PostAsync($"{Route}/{request.Id}/approve", new CorrectionDecision(request.Version));
        Assert.Equal(HttpStatusCode.Conflict, old.StatusCode);
        var more = await ActionAsync(ctx.Approver, request.Id, "more-information", new CorrectionDecision(request.Version, "Please resubmit to confirm your requested departure time."));
        clock.Set(clock.GetUtcNow().AddMinutes(1));
        var revised = await ActionAsync(ctx.Data.Browser, request.Id, "revise", new CorrectionRevision(more.Version, "I confirm my requested departure now.", null, null));
        Assert.Equal(clock.GetUtcNow().UtcDateTime, revised.RequestedOutUtc);
        await ActionAsync(ctx.Approver, request.Id, "approve", new CorrectionDecision(revised.Version));
        Assert.Equal(revised.RequestedOutUtc, await ctx.Data.ScalarAsync<DateTime>("SELECT CheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND Id=@Id;", new { Id = session.Id }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OvernightEarlyApprovalClosesPreviousWorkingDateAtRequestSubmissionTime()
    {
        var date = DateTime.UtcNow.Date;
        var clock = new MutableClock(new DateTimeOffset(date.AddHours(19), TimeSpan.Zero)); // next date 00:45 Nepal
        await using var ctx = await Context.CreateAsync(clock);
        await ctx.Data.ExecuteAsync("""
            DECLARE @Shift uniqueidentifier=NEWID();
            INSERT scheduling.WorkShifts(Id,OrganizationId,Code,Name) VALUES(@Shift,@Org,'NIGHT','Night shift');
            INSERT scheduling.ShiftRevisions(Id,OrganizationId,ShiftId,Name,EffectiveFrom,TimeZoneId,StartTime,EndTime,WorkingDaysMask,GraceMinutes,FullDayMinutes,HalfDayMinutes,OvertimeEligible,OptionalHolidayQuota,IsActive,CreatedByUserId)
            VALUES(NEWID(),@Org,@Shift,'Night shift',@Date,'Asia/Kathmandu','22:00','06:00',127,0,480,240,0,0,1,@User);
            INSERT scheduling.EmployeeShiftAssignments(Id,OrganizationId,EmployeeId,ShiftId,EffectiveFrom,CreatedByUserId)
            VALUES(NEWID(),@Org,@Employee,@Shift,@Date,@User);
            """, new { Date = date.AddDays(-1), User = ctx.Data.UserId, ctx.Employee });
        using var opened = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        var attendance = (await opened.Content.ReadFromJsonAsync<AttendanceItem>())!;
        clock.Set(new DateTimeOffset(date.AddHours(19).AddMinutes(15), TimeSpan.Zero)); // next day 01:00
        var submitted = clock.GetUtcNow().UtcDateTime;
        var request = await CreateAsync(ctx, new(attendance.WorkingDate, Assert.Single(attendance.Sessions).Id, "EarlyCheckOut", null, null, "Overnight medical appointment."));
        clock.Set(clock.GetUtcNow().AddMinutes(30));
        await ActionAsync(ctx.Approver, request.Id, "approve", new CorrectionDecision(request.Version));
        Assert.Equal(submitted, await ctx.Data.ScalarAsync<DateTime>("SELECT CheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND AttendanceRecordId=@Record;", new { Record = attendance.Id }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task MissedCheckOutCorrectionRecordsTheWorkingDayEndTime()
    {
        var today = DateTime.UtcNow.Date;
        var clock = new MutableClock(new DateTimeOffset(today.AddHours(4), TimeSpan.Zero)); // 09:45 Nepal; office 09:00-17:00 (11:15 UTC)
        await using var ctx = await Context.CreateAsync(clock);
        using var opened = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        var attendance = (await opened.Content.ReadFromJsonAsync<AttendanceItem>())!;
        var session = Assert.Single(attendance.Sessions);
        var input = new CorrectionInput(attendance.WorkingDate, session.Id, "MissingCheckOut", null, Iso(today.AddHours(13)), "I forgot to check out.");
        clock.Set(clock.GetUtcNow().AddMinutes(1));
        using var stillOpen = await ctx.Data.Browser.PostAsync(Route, input);
        Assert.Equal(HttpStatusCode.Conflict, stillOpen.StatusCode);

        clock.Set(new DateTimeOffset(today.AddHours(12).AddMinutes(16), TimeSpan.Zero)); // 18:01 Nepal, past the 60-minute grace
        using var missed = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-out", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, missed.StatusCode);
        Assert.Contains("checkout_missed", await missed.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        using var currentResponse = await ctx.Data.Browser.GetAsync("/api/v1/attendance/current");
        var current = (await currentResponse.Content.ReadFromJsonAsync<AttendanceCurrent>())!;
        Assert.Null(current.OpenSessionId); Assert.False(current.CanCheckOut); Assert.False(current.CanCheckIn);
        Assert.Equal("MissedCheckOut", current.Record!.Completeness); Assert.Equal(0, current.Record.WorkedSeconds);

        var request = await CreateAsync(ctx, input);
        Assert.Equal(today.AddHours(11).AddMinutes(15), request.RequestedOutUtc); // the day's end time, not the client's value
        await ActionAsync(ctx.Approver, request.Id, "approve", new CorrectionDecision(request.Version));
        Assert.Equal(today.AddHours(11).AddMinutes(15), await ctx.Data.ScalarAsync<DateTime>("SELECT CheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND Id=@Id;", new { Id = session.Id }));
        Assert.Equal(0, await ctx.Data.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND MissedCheckOutAtUtc IS NOT NULL;"));
        Assert.Equal("Complete", await ctx.Data.ScalarAsync<string>("SELECT Completeness FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND Id=@Id;", new { attendance.Id }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task PendingEarlyCheckoutStaysApprovableAfterTheDayIsMarkedMissed()
    {
        var today = DateTime.UtcNow.Date;
        var clock = new MutableClock(new DateTimeOffset(today.AddHours(4), TimeSpan.Zero));
        await using var ctx = await Context.CreateAsync(clock);
        using var opened = await ctx.Data.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        var attendance = (await opened.Content.ReadFromJsonAsync<AttendanceItem>())!;
        clock.Set(clock.GetUtcNow().AddHours(2));
        var departure = clock.GetUtcNow().UtcDateTime;
        var request = await CreateAsync(ctx, new(attendance.WorkingDate, Assert.Single(attendance.Sessions).Id, "EarlyCheckOut", null, null, "Family emergency."));
        clock.Set(new DateTimeOffset(today.AddHours(12).AddMinutes(30), TimeSpan.Zero)); // 18:15 Nepal, after the 18:00 deadline
        using var currentResponse = await ctx.Data.Browser.GetAsync("/api/v1/attendance/current");
        Assert.Equal("MissedCheckOut", (await currentResponse.Content.ReadFromJsonAsync<AttendanceCurrent>())!.Record!.Completeness);
        await ActionAsync(ctx.Approver, request.Id, "approve", new CorrectionDecision(request.Version));
        Assert.Equal(departure, await ctx.Data.ScalarAsync<DateTime>("SELECT CheckOutAtUtc FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND AttendanceRecordId=@Record;", new { Record = attendance.Id }));
        Assert.Equal("Complete", await ctx.Data.ScalarAsync<string>("SELECT Completeness FROM attendance.AttendanceRecords WHERE OrganizationId=@Org AND Id=@Id;", new { attendance.Id }));
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Set(DateTimeOffset value) => current = value;
    }
    private sealed class Context : IAsyncDisposable
    {
        public required AuthFixture Data { get; init; }
        public required Guid Employee { get; init; }
        public required Guid AuthorityRole { get; init; }
        public required Guid ApproverUser { get; init; }
        public required TestBrowser Approver { get; init; }
        public static async Task<Context> CreateAsync(TimeProvider? correctionClock = null)
        {
            var data = await AuthFixture.CreateAsync(services =>
            {
                services.Configure<AttendanceCorrectionOptions>(settings => { settings.WindowDays = 7; settings.MaximumSessionHours = 24; });
                if (correctionClock is not null) services.AddScoped<AttendanceService>(provider => new(provider.GetRequiredService<SqlConnectionFactory>(), provider.GetRequiredService<IOptions<AuthOptions>>(), correctionClock, provider.GetRequiredService<AttendanceScheduleResolver>()));
                if (correctionClock is not null) services.AddScoped<CorrectionService>(provider => new(provider.GetRequiredService<SqlConnectionFactory>(), provider.GetRequiredService<IOptions<AuthOptions>>(), provider.GetRequiredService<IOptions<AttendanceCorrectionOptions>>(), correctionClock, provider.GetRequiredService<AttendanceScheduleResolver>()));
            });
            var employee = Guid.NewGuid(); var authority = Guid.NewGuid(); var approver = Guid.NewGuid(); var email = $"approver-{approver:N}@example.invalid";
            await data.ExecuteAsync("""
                INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status) VALUES(@Employee,@Org,@User,@Code,'Correction','Employee',@Email,'2000-01-01','Active');
                UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p WHERE r.OrganizationId=@Org AND r.Code='Employee' AND p.Code='attendance.correction.create' AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=@Org AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
                INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(@Authority,@Org,'CorrectionTestAuthority','Correction test authority');
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,@Authority,Id FROM auth.Permissions WHERE Code IN ('attendance.correction.approve','attendance.correction.manage');
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible) VALUES(@Approver,@Org,@ApproverEmail,@Normalized,'Approver','Administrator','Active',1);
                INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@Approver,@Authority);
                INSERT people.ApprovalAssignments(Id,OrganizationId,RequestKind,EmployeeId,ApproverUserId,EffectiveFrom,CreatedByUserId) VALUES(NEWID(),@Org,'AttendanceCorrection',@Employee,@Approver,'2000-01-01',@User);
                """, new { Employee = employee, User = data.UserId, Code = employee.ToString("N"), data.Email, Authority = authority, Approver = approver, ApproverEmail = email, Normalized = email.ToUpperInvariant() });
            await data.LoginAsync();
            var shell = new Context { Data = data, Employee = employee, AuthorityRole = authority, ApproverUser = approver, Approver = data.NewBrowser() };
            await shell.LoginBrowserAsync(shell.Approver, email); return shell;
        }
        public async Task<(Guid Id, string Email)> AddApproverAsync()
        {
            var id = Guid.NewGuid(); var email = $"approver-{id:N}@example.invalid";
            await Data.ExecuteAsync("INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible) VALUES(@User,@Org,@Email,@Normalized,'Replacement approver','Administrator','Active',1); INSERT auth.UserRoles(OrganizationId,UserId,RoleId) VALUES(@Org,@User,@Role);", new { User = id, Email = email, Normalized = email.ToUpperInvariant(), Role = AuthorityRole });
            return (id, email);
        }
        public async Task<TestBrowser> LoginAsync(string email)
        {
            var browser = Data.NewBrowser(); await LoginBrowserAsync(browser, email); return browser;
        }
        private async Task LoginBrowserAsync(TestBrowser browser, string email)
        {
            await browser.CsrfAsync();
            using var response = await browser.PostAsync("/request-otp", new { email });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var challenge = (await response.Content.ReadFromJsonAsync<OtpResponse>())!.ChallengeId;
            var cipher = await Data.ScalarAsync<byte[]>("SELECT EncryptedPayload FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND LoginOtpId=@Challenge;", new { Challenge = challenge });
            var key = await Data.ScalarAsync<string>("SELECT EncryptionKeyVersion FROM auth.AuthEmailDispatches WHERE OrganizationId=@Org AND LoginOtpId=@Challenge;", new { Challenge = challenge });
            var code = Data.Factory.Services.GetRequiredService<AuthCrypto>().DecryptEmail(cipher, key).Code;
            using var verified = await browser.PostAsync("/verify-otp", new { challengeId = challenge, otp = code });
            Assert.Equal(HttpStatusCode.OK, verified.StatusCode); await browser.CsrfAsync();
        }
        public async Task<Guid> SeedSessionAsync()
        {
            var record = Guid.NewGuid(); var session = Guid.NewGuid();
            await Data.ExecuteAsync("INSERT attendance.AttendanceRecords(Id,OrganizationId,EmployeeId,WorkingDate,TimeZoneId,Classification,Completeness) VALUES(@Record,@Org,@Employee,@Date,'Asia/Kathmandu','Unclassified','Complete'); INSERT attendance.AttendanceSessions(Id,OrganizationId,AttendanceRecordId,EmployeeId,CheckInAtUtc,CheckOutAtUtc,Source) VALUES(@Session,@Org,@Record,@Employee,@Start,@End,'SelfService');", new { Record = record, Session = session, Employee, Date = Day, Start = Day.AddHours(3), End = Day.AddHours(6) });
            return session;
        }
        public async ValueTask DisposeAsync() { Approver.Dispose(); await Data.DisposeAsync(); }
    }
}
