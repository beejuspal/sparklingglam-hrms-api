using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.Attendance;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

public sealed class BasicAttendanceTests
{
    private const string Base = "/api/v1/attendance";

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ServerClockSessionAndSecondsAreRecordedWithoutClassification()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time);
        var key = Guid.NewGuid().ToString();
        var initial = await ActionAsync(f.Browser, "/check-in", key);
        Assert.Equal("Unclassified", initial.Classification); Assert.Equal("Open", initial.Completeness);
        Assert.Equal(time.GetUtcNow().UtcDateTime, Assert.Single(initial.Sessions).CheckInAtUtc);
        Assert.Equal(DateTimeKind.Utc, initial.Sessions[0].CheckInAtUtc.Kind);
        time.Advance(TimeSpan.FromMinutes(35)); var closed = await ActionAsync(f.Browser, "/check-out");
        Assert.Equal("Complete", closed.Completeness); Assert.Equal(2100, closed.WorkedSeconds); Assert.Equal(0, closed.BreakSeconds);
        var replay = await ActionAsync(f.Browser, "/check-in", key);
        Assert.Equal(initial.Version, replay.Version); Assert.Equal(initial.Id, replay.Id);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
        Assert.Equal(2, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceAuditLogs WHERE OrganizationId=@Org;"));
        using var history = await f.Browser.GetAsync($"{Base}/me?from={closed.WorkingDate}&to={closed.WorkingDate}&page=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        var page = (await history.Content.ReadFromJsonAsync<AttendancePage>())!;
        Assert.Equal(1, page.Total); Assert.Equal(2100, Assert.Single(page.Items).WorkedSeconds);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SimultaneousIdenticalRequestsReplayOnePersistedEffect()
    {
        await using var f = await FixtureAsync(new AttendanceClock()); using var other = f.Browser.Clone();
        var key = Guid.NewGuid().ToString();
        var requests = await Task.WhenAll(f.Browser.PostAsync(Base + "/check-in", new { }, key), other.PostAsync(Base + "/check-in", new { }, key));
        try
        {
            Assert.All(requests, result => Assert.Equal(HttpStatusCode.OK, result.StatusCode));
            var first = (await requests[0].Content.ReadFromJsonAsync<AttendanceItem>())!;
            var second = (await requests[1].Content.ReadFromJsonAsync<AttendanceItem>())!;
            Assert.Equal(first.Id, second.Id); Assert.Equal(first.Version, second.Version);
            Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org;"));
            Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.OperationResults WHERE OrganizationId=@Org;"));
            Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceAuditLogs WHERE OrganizationId=@Org;"));
        }
        finally { foreach (var result in requests) result.Dispose(); }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ConcurrentDifferentCheckInsHaveOnlyOneWinnerAndOpenSession()
    {
        await using var f = await FixtureAsync(new AttendanceClock()); using var other = f.Browser.Clone();
        var results = await Task.WhenAll(f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString()), other.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString()));
        try { Assert.Single(results, result => result.StatusCode == HttpStatusCode.OK); Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict); }
        finally { foreach (var result in results) result.Dispose(); }
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND CheckOutAtUtc IS NULL;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ConcurrentHistoryAndCheckoutReturnAConsistentRecordWithoutLockOrderFailures()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time); using var reader = f.Browser.Clone();
        for (var index = 0; index < 4; index++)
        {
            time.Advance(TimeSpan.FromSeconds(1)); var opened = await ActionAsync(f.Browser, "/check-in"); time.Advance(TimeSpan.FromSeconds(2));
            var responses = await Task.WhenAll(reader.GetAsync($"{Base}/me?from={opened.WorkingDate}&to={opened.WorkingDate}"), f.Browser.PostAsync(Base + "/check-out", new { }, Guid.NewGuid().ToString()));
            try
            {
                Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
                var page = (await responses[0].Content.ReadFromJsonAsync<AttendancePage>())!;
                var record = Assert.Single(page.Items);
                Assert.Equal(record.Sessions.Any(session => session.CheckOutAtUtc is null) ? "Open" : "Complete", record.Completeness);
                Assert.True(record.WorkedSeconds >= 0);
            }
            finally { foreach (var response in responses) response.Dispose(); }
            time.Advance(TimeSpan.FromDays(1));
        }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RemovedBreakRoutesCannotCreateBreaksAndCheckoutBlocksAnotherCheckInForThatDay()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time);
        await ActionAsync(f.Browser, "/check-in");
        foreach (var route in new[] { "/breaks/start", "/breaks/end" })
        {
            using var removed = await f.Browser.PostAsync(Base + route, new { }, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);
        }
        time.Advance(TimeSpan.FromMinutes(1)); await ActionAsync(f.Browser, "/check-out");
        time.Advance(TimeSpan.FromSeconds(1));
        using var blocked = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var current = await f.Browser.GetAsync(Base + "/current");
        var state = (await current.Content.ReadFromJsonAsync<AttendanceCurrent>())!;
        Assert.False(state.CanCheckIn); Assert.False(state.CanCheckOut); Assert.Null(state.OpenSessionId);
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceBreaks WHERE OrganizationId=@Org;"));
        time.Advance(TimeSpan.FromDays(1)); await ActionAsync(f.Browser, "/check-in");
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ExactOfficeBoundariesAreEnforcedByServerAndCurrentState()
    {
        var time = new AttendanceClock(); time.Advance(TimeSpan.FromHours(-8).Subtract(TimeSpan.FromSeconds(1)));
        await using var f = await FixtureAsync(time);
        using var early = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        using var before = await f.Browser.GetAsync(Base + "/current");
        Assert.False((await before.Content.ReadFromJsonAsync<AttendanceCurrent>())!.CanCheckIn);
        time.Advance(TimeSpan.FromSeconds(1)); await ActionAsync(f.Browser, "/check-in");
        time.Advance(TimeSpan.FromHours(8).Subtract(TimeSpan.FromSeconds(1)));
        using var denied = await f.Browser.PostAsync(Base + "/check-out", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        using var beforeEnd = await f.Browser.GetAsync(Base + "/current");
        Assert.False((await beforeEnd.Content.ReadFromJsonAsync<AttendanceCurrent>())!.CanCheckOut);
        time.Advance(TimeSpan.FromSeconds(1));
        using var atEnd = await f.Browser.GetAsync(Base + "/current");
        Assert.True((await atEnd.Content.ReadFromJsonAsync<AttendanceCurrent>())!.CanCheckOut);
        await ActionAsync(f.Browser, "/check-out");
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task CrossingLocalMidnightKeepsCheckoutOnTheOriginalWorkingDate()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time);
        var opened = await ActionAsync(f.Browser, "/check-in");
        time.Advance(TimeSpan.FromHours(7).Add(TimeSpan.FromMinutes(1)));
        using var current = await f.Browser.GetAsync(Base + "/current");
        Assert.Equal(opened.Id, (await current.Content.ReadFromJsonAsync<AttendanceCurrent>())!.Record!.Id);
        var closed = await ActionAsync(f.Browser, "/check-out"); Assert.Equal(opened.WorkingDate, closed.WorkingDate);
        using var earlyNextDay = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, earlyNextDay.StatusCode);
        time.Advance(TimeSpan.FromHours(9)); var next = await ActionAsync(f.Browser, "/check-in");
        Assert.NotEqual(opened.Id, next.Id); Assert.NotEqual(opened.WorkingDate, next.WorkingDate);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task InvalidBodyMissingKeyCsrfAndReusedKeyCannotCreateAnExtraEffect()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time);
        using var missing = await f.Browser.PostAsync(Base + "/check-in", new { }); Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var forged = await f.Browser.PostAsync(Base + "/check-in", new { employeeId = Guid.NewGuid(), atUtc = "2000-01-01T00:00:00Z" }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        var csrf = f.Browser.Csrf; f.Browser.Csrf = null;
        using var noCsrf = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString()); Assert.Equal(HttpStatusCode.Forbidden, noCsrf.StatusCode); f.Browser.Csrf = csrf;
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org;"));
        var key = Guid.NewGuid().ToString(); await ActionAsync(f.Browser, "/check-in", key); time.Advance(TimeSpan.FromSeconds(2));
        using var reused = await f.Browser.PostAsync(Base + "/check-out", new { }, key); Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceSessions WHERE OrganizationId=@Org AND CheckOutAtUtc IS NULL;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OwnTeamAllAndForeignOrganizationHistoriesAreEnforcedByTheServer()
    {
        await using var f = await FixtureAsync(new AttendanceClock());
        var employee = await f.ScalarAsync<Guid>("SELECT EmployeeId FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = f.UserId });
        var report = Guid.NewGuid(); var peer = Guid.NewGuid();
        await f.ExecuteAsync("""
            INSERT people.Employees(Id,OrganizationId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Report,@Org,@ReportCode,'Direct','Report','report@example.invalid','2000-01-01','Active'),(@Peer,@Org,@PeerCode,'Other','Peer','peer@example.invalid','2000-01-01','Active');
            INSERT people.EmployeeManagerAssignments(Id,OrganizationId,EmployeeId,ManagerEmployeeId,EffectiveFrom,CreatedByUserId)
            VALUES(NEWID(),@Org,@Report,@Manager,'2000-01-01',@User);
            """, new { Report = report, Peer = peer, Manager = employee, User = f.UserId, ReportCode = report.ToString("N"), PeerCode = peer.ToString("N") });
        using var ownDenied = await f.Browser.GetAsync($"{Base}/employees/{report}?from=2026-01-01&to=2026-12-31"); Assert.Equal(HttpStatusCode.NotFound, ownDenied.StatusCode);
        await GrantAsync(f, "attendance.read.team");
        using var team = await f.Browser.GetAsync($"{Base}/employees/{report}?from=2026-01-01&to=2026-12-31"); Assert.Equal(HttpStatusCode.OK, team.StatusCode);
        using var notTeam = await f.Browser.GetAsync($"{Base}/employees/{peer}?from=2026-01-01&to=2026-12-31"); Assert.Equal(HttpStatusCode.NotFound, notTeam.StatusCode);
        await GrantAsync(f, "attendance.read.all");
        using var all = await f.Browser.GetAsync($"{Base}/employees/{peer}?from=2026-01-01&to=2026-12-31"); Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        await using var foreign = await FixtureAsync(new AttendanceClock()); var foreignEmployee = await foreign.ScalarAsync<Guid>("SELECT EmployeeId FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = foreign.UserId });
        using var hidden = await f.Browser.GetAsync($"{Base}/employees/{foreignEmployee}?from=2026-01-01&to=2026-12-31"); Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        await f.ExecuteAsync("UPDATE people.Employees SET Status='Inactive' WHERE OrganizationId=@Org AND Id=@Employee;", new { Employee = employee });
        using var blocked = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString()); Assert.Equal(HttpStatusCode.Unauthorized, blocked.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task CheckoutUsesCapturedWorkingDateTimezoneIfOrganizationTimezoneChanges()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time);
        await ActionAsync(f.Browser, "/check-in");
        await f.ExecuteAsync("UPDATE org.Organizations SET TimeZoneId='UTC' WHERE Id=@Org;");
        time.Advance(TimeSpan.FromSeconds(1));
        using var current = await f.Browser.GetAsync(Base + "/current");
        Assert.True((await current.Content.ReadFromJsonAsync<AttendanceCurrent>())!.CanCheckOut);
        Assert.Equal("Complete", (await ActionAsync(f.Browser, "/check-out")).Completeness);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task HistoryDefaultsToSevenOrganizationLocalDatesAndPreservesCustomRange()
    {
        var time = new AttendanceClock(); await using var f = await FixtureAsync(time);
        var current = await ActionAsync(f.Browser, "/check-in");
        var today = DateTime.ParseExact(current.WorkingDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        foreach (var date in new[] { today.AddDays(-6), today.AddDays(-7) })
            await f.ExecuteAsync("""
                DECLARE @Record uniqueidentifier=NEWID();
                INSERT attendance.AttendanceRecords(Id,OrganizationId,EmployeeId,WorkingDate,TimeZoneId,Classification,Completeness)
                VALUES(@Record,@Org,@Employee,@Date,'Asia/Kathmandu','Unclassified','Complete');
                INSERT attendance.AttendanceSessions(Id,OrganizationId,AttendanceRecordId,EmployeeId,CheckInAtUtc,CheckOutAtUtc,Source)
                VALUES(NEWID(),@Org,@Record,@Employee,@Start,@End,'SelfService');
                """, new { Employee = current.EmployeeId, Date = date, Start = date.AddHours(4), End = date.AddHours(5) });
        foreach (var route in new[] { "/me", $"/employees/{current.EmployeeId}" })
        {
            using var response = await f.Browser.GetAsync(Base + route);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = (await response.Content.ReadFromJsonAsync<AttendancePage>())!;
            Assert.Equal(current.EmployeeId, page.Employee.Id);
            Assert.Equal("Attendance Employee", page.Employee.FullName);
            Assert.Equal(f.UserId.ToString("N"), page.Employee.EmployeeCode);
            Assert.Equal(f.Email, page.Employee.WorkEmail);
            Assert.Equal(today.AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), page.From);
            Assert.Equal(current.WorkingDate, page.To); Assert.Equal(2, page.Total);
            Assert.DoesNotContain(page.Items, item => item.WorkingDate == today.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }
        var earlier = today.AddDays(-7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var custom = await f.Browser.GetAsync($"{Base}/me?from={earlier}&to={earlier}");
        Assert.Equal(1, (await custom.Content.ReadFromJsonAsync<AttendancePage>())!.Total);
        using var incomplete = await f.Browser.GetAsync($"{Base}/me?from={earlier}");
        Assert.Equal(HttpStatusCode.BadRequest, incomplete.StatusCode);
        var emptyDate = today.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        using var empty = await f.Browser.GetAsync($"{Base}/employees/{current.EmployeeId}?from={emptyDate}&to={emptyDate}");
        var emptyPage = (await empty.Content.ReadFromJsonAsync<AttendancePage>())!;
        Assert.Empty(emptyPage.Items);
        Assert.Equal(current.EmployeeId, emptyPage.Employee.Id);
        Assert.Equal("Attendance Employee", emptyPage.Employee.FullName);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task NoCheckOutByEndTimePlusGraceMarksTheDayAbsentAndFreesTheNextDay()
    {
        var time = new AttendanceClock(); time.Advance(TimeSpan.FromHours(-4)); // 13:00 Nepal; the clock's default is the 17:00 end time
        await using var f = await FixtureAsync(time, grace: 5);
        var opened = await ActionAsync(f.Browser, "/check-in");
        var end = opened.Sessions[0].CheckInAtUtc.AddHours(4);
        time.Advance(TimeSpan.FromHours(4).Add(TimeSpan.FromMinutes(5))); // exactly 17:05: still allowed
        using (var atDeadline = await f.Browser.GetAsync(Base + "/current"))
        {
            var state = (await atDeadline.Content.ReadFromJsonAsync<AttendanceCurrent>())!;
            Assert.True(state.CanCheckOut); Assert.Equal("17:05", state.CheckOutDeadlineTime);
        }
        time.Advance(TimeSpan.FromSeconds(1));
        using (var late = await f.Browser.PostAsync(Base + "/check-out", new { }, Guid.NewGuid().ToString()))
        {
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            Assert.Contains("checkout_missed", await late.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var history = await f.Browser.GetAsync($"{Base}/me?from={opened.WorkingDate}&to={opened.WorkingDate}"))
        {
            var day = Assert.Single((await history.Content.ReadFromJsonAsync<AttendancePage>())!.Items);
            Assert.Equal("MissedCheckOut", day.Completeness); Assert.Equal(0, day.WorkedSeconds);
            Assert.Null(day.Sessions[0].CheckOutAtUtc); Assert.Equal(end.AddMinutes(5), day.Sessions[0].MissedCheckOutAtUtc);
        }
        using (var sameDay = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString()))
            Assert.Equal(HttpStatusCode.Conflict, sameDay.StatusCode);
        time.Advance(TimeSpan.FromHours(20)); // next day 13:00
        var next = await ActionAsync(f.Browser, "/check-in");
        Assert.NotEqual(opened.WorkingDate, next.WorkingDate);
        time.Advance(TimeSpan.FromHours(4).Subtract(TimeSpan.FromMinutes(5))); // next day 17:00:01
        Assert.Equal("Complete", (await ActionAsync(f.Browser, "/check-out")).Completeness);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task CheckInClosesWithTheCheckOutDeadline()
    {
        var time = new AttendanceClock(); time.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1))); // 17:05:01 Nepal
        await using var f = await FixtureAsync(time, grace: 5);
        using var late = await f.Browser.PostAsync(Base + "/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        using var current = await f.Browser.GetAsync(Base + "/current");
        Assert.False((await current.Content.ReadFromJsonAsync<AttendanceCurrent>())!.CanCheckIn);
    }

    private static async Task<AuthFixture> FixtureAsync(AttendanceClock time, int grace = 720)
    {
        var f = await AuthFixture.CreateAsync(services =>
        {
            services.AddScoped<AttendanceService>(provider => new(provider.GetRequiredService<SqlConnectionFactory>(),
                provider.GetRequiredService<IOptions<AuthOptions>>(), time, provider.GetRequiredService<AttendanceScheduleResolver>()));
            services.Configure<BasicAttendanceOptions>(options => { options.OfficeStartTime = "09:00"; options.OfficeEndTime = "17:00"; options.CheckOutGraceMinutes = grace; });
        });
        await f.ExecuteAsync("""
            DECLARE @Employee uniqueidentifier=NEWID();
            INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Employee,@Org,@User,@Code,'Attendance','Employee',@Email,'2000-01-01','Active');
            UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
            INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
            SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p WHERE r.OrganizationId=@Org AND r.Code='Employee' AND p.Code='attendance.write.own'
            AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=@Org AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
            """, new { User = f.UserId, Code = f.UserId.ToString("N"), f.Email });
        await f.LoginAsync(); return f;
    }
    private static async Task GrantAsync(AuthFixture f, string permission)
    {
        await f.ExecuteAsync("""
            IF NOT EXISTS(SELECT 1 FROM auth.Roles WHERE OrganizationId=@Org AND Code='AttendanceTestAuthority') INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(NEWID(),@Org,'AttendanceTestAuthority','Test authority');
            INSERT auth.UserRoles(OrganizationId,UserId,RoleId) SELECT @Org,@User,r.Id FROM auth.Roles r WHERE r.OrganizationId=@Org AND r.Code='AttendanceTestAuthority' AND NOT EXISTS(SELECT 1 FROM auth.UserRoles ur WHERE ur.OrganizationId=@Org AND ur.UserId=@User AND ur.RoleId=r.Id);
            INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId) SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p WHERE r.OrganizationId=@Org AND r.Code='AttendanceTestAuthority' AND p.Code=@Permission AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=@Org AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
            """, new { User = f.UserId, Permission = permission });
    }
    private static async Task<AttendanceItem> ActionAsync(TestBrowser browser, string path, string? key = null)
    {
        using var response = await browser.PostAsync(Base + path, new { }, key ?? Guid.NewGuid().ToString());
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode == HttpStatusCode.OK ? null : await response.Content.ReadAsStringAsync()); return (await response.Content.ReadFromJsonAsync<AttendanceItem>())!;
    }
    private sealed class AttendanceClock : TimeProvider
    {
        private DateTimeOffset value = new(DateTime.UtcNow.Date.AddHours(11).AddMinutes(15), TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => value;
        public void Advance(TimeSpan duration) => value += duration;
    }
}
