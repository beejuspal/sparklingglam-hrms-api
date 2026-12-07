using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.Scheduling;

namespace HRMS.IntegrationTests;

public sealed class SchedulingTests
{
    private const string Base = "/api/v1/scheduling";
    private static ShiftInput Shift(string from = "2026-01-01", string? version = null) => new("DAY", "Day shift", from, "Asia/Kathmandu", "09:00", "17:00", [1, 2, 3, 4, 5], 10, 480, 240, false, 1, true, version);
    private static async Task<AuthFixture> FixtureAsync(bool manage = true)
    {
        var f = await AuthFixture.CreateAsync(); var employee = Guid.NewGuid();
        await f.ExecuteAsync("""
            INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Employee,@Org,@User,'SCHEDULE-1','Schedule','Employee',@Email,'2020-01-01','Active');
            UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
            INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
            SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
            WHERE r.OrganizationId=@Org AND (p.Code='holiday.select.own' OR (@Manage=1 AND p.Code IN ('scheduling.manage','holiday.manage')));
            """, new { Employee = employee, User = f.UserId, f.Email, Manage = manage });
        await f.LoginAsync(); return f;
    }
    private static async Task<T> PostAsync<T>(AuthFixture f, string route, object input)
    {
        using var response = await f.Browser.PostAsync(Base + route, input);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<T>())!;
    }
    private static Task<Guid> EmployeeAsync(AuthFixture f) => f.ScalarAsync<Guid>("SELECT EmployeeId FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;", new { User = f.UserId });

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RevisionsAreAppendOnlyAssignmentsDoNotOverlapAndUnassignedCalendarIsExplicit()
    {
        await using var f = await FixtureAsync(); var employee = await EmployeeAsync(f);
        using var empty = await f.Browser.GetAsync(Base + "/me/calendar?from=2026-11-28&to=2026-11-28");
        Assert.Equal("Unconfigured", Assert.Single((await empty.Content.ReadFromJsonAsync<EmployeeCalendar>())!.Days).Kind);
        var shift = await PostAsync<ShiftItem>(f, "/shifts", Shift());
        await PostAsync<ShiftAssignmentItem>(f, $"/employees/{employee}/assignments", new AssignmentInput(shift.Id, "2026-01-01", null));
        using var overlap = await f.Browser.PostAsync(Base + $"/employees/{employee}/assignments", new AssignmentInput(shift.Id, "2026-02-01", null));
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        var revised = await PostAsync<ShiftItem>(f, $"/shifts/{shift.Id}/revisions", Shift("2026-12-01", shift.Version) with { StartTime = "10:00", EndTime = "18:00" });
        Assert.Equal(2, revised.Revisions.Length); Assert.Equal("09:00", revised.Revisions[0].StartTime);
        using var duplicateDate = await f.Browser.PostAsync(Base + $"/shifts/{shift.Id}/revisions", Shift("2026-12-01", revised.Version));
        Assert.Equal(HttpStatusCode.Conflict, duplicateDate.StatusCode);
        using var stale = await f.Browser.PostAsync(Base + $"/shifts/{shift.Id}/revisions", Shift("2027-01-01", shift.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task MandatoryHolidayConflictAndSpecialWorkingOverrideAreVisibleWithoutChangingAttendance()
    {
        await using var f = await FixtureAsync(); var employee = await EmployeeAsync(f);
        var shift = await PostAsync<ShiftItem>(f, "/shifts", Shift());
        await PostAsync<ShiftAssignmentItem>(f, $"/employees/{employee}/assignments", new AssignmentInput(shift.Id, "2026-01-01", null));
        await PostAsync<HolidayItem>(f, "/holidays", new HolidayInput("Paid", "2026-11-28", "", "Mandatory", true, true, "None"));
        await PostAsync<HolidayItem>(f, "/holidays", new HolidayInput("Unpaid", "2026-11-28", "", "Mandatory", false, true, "None"));
        using var conflict = await f.Browser.GetAsync(Base + "/me/calendar?from=2026-11-28&to=2026-11-28");
        Assert.Equal("Conflict", Assert.Single((await conflict.Content.ReadFromJsonAsync<EmployeeCalendar>())!.Days).Kind);
        await PostAsync<SpecialDayItem>(f, "/special-days", new SpecialDayInput("2026-11-28", null, true, "Approved work day", true));
        using var resolved = await f.Browser.GetAsync(Base + "/me/calendar?from=2026-11-28&to=2026-11-28");
        var day = Assert.Single((await resolved.Content.ReadFromJsonAsync<EmployeeCalendar>())!.Days);
        Assert.Equal("WorkingDay", day.Kind); Assert.Empty(day.HolidayIds);
        Assert.Equal(0, await f.ScalarAsync<int>("SELECT COUNT(*) FROM attendance.AttendanceRecords WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OptionalSelectionUsesExplicitPeriodQuotaAndCancellationVersion()
    {
        await using var f = await FixtureAsync(); var employee = await EmployeeAsync(f);
        var shift = await PostAsync<ShiftItem>(f, "/shifts", Shift());
        await PostAsync<ShiftAssignmentItem>(f, $"/employees/{employee}/assignments", new AssignmentInput(shift.Id, "2026-01-01", null));
        var period = await PostAsync<PeriodItem>(f, "/periods", new PeriodInput("Leave", "Explicit period", "2030-01-01", "2031-01-01"));
        var holiday = await PostAsync<HolidayItem>(f, "/holidays", new HolidayInput("Optional", "2030-06-01", "", "Optional", true, true, "None"));
        using var wrongPeriod = await f.Browser.PostAsync(Base + "/me/optional-holidays", new OptionalSelectionInput(holiday.Id, "2030-06-01", Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, wrongPeriod.StatusCode);
        var selection = await PostAsync<OptionalSelectionItem>(f, "/me/optional-holidays", new OptionalSelectionInput(holiday.Id, "2030-06-01", period.Id));
        var other = await PostAsync<HolidayItem>(f, "/holidays", new HolidayInput("Another", "2030-06-02", "", "Optional", true, true, "None"));
        using var quota = await f.Browser.PostAsync(Base + "/me/optional-holidays", new OptionalSelectionInput(other.Id, "2030-06-02", period.Id));
        Assert.Equal(HttpStatusCode.Conflict, quota.StatusCode);
        var cancelled = await PostAsync<OptionalSelectionItem>(f, $"/me/optional-holidays/{selection.Id}/cancel", new OptionalSelectionCancellation(selection.Version));
        Assert.Equal("Cancelled", cancelled.Status);
        using var stale = await f.Browser.PostAsync(Base + $"/me/optional-holidays/{selection.Id}/cancel", new OptionalSelectionCancellation(selection.Version));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        await PostAsync<OptionalSelectionItem>(f, "/me/optional-holidays", new OptionalSelectionInput(other.Id, "2030-06-02", period.Id));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task EmployeeCannotManageSchedulesOrReadUnrelatedCalendar()
    {
        await using var f = await FixtureAsync(false);
        using var write = await f.Browser.PostAsync(Base + "/shifts", Shift()); Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        using var other = await f.Browser.GetAsync(Base + $"/employees/{Guid.NewGuid()}/calendar?from=2026-11-28&to=2026-11-28"); Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        using var own = await f.Browser.GetAsync(Base + "/me/calendar?from=2026-11-28&to=2026-11-28"); Assert.Equal(HttpStatusCode.OK, own.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AnnualBikramHolidayRecursByBsMonthAndDay()
    {
        await using var f = await FixtureAsync();
        await PostAsync<HolidayItem>(f, "/holidays", new HolidayInput("Nepali New Year", "2025-04-14", "", "Mandatory", true, true, "AnnualBikramSambat"));
        using var response = await f.Browser.GetAsync(Base + "/me/calendar?from=2026-04-14&to=2026-04-15");
        var days = (await response.Content.ReadFromJsonAsync<EmployeeCalendar>())!.Days;
        Assert.Equal("Holiday", days[0].Kind); Assert.Equal("Unconfigured", days[1].Kind);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task RevisionCannotOverlapPreviousOvernightWindowAndFailedChangeRollsBack()
    {
        await using var f = await FixtureAsync(); var employee = await EmployeeAsync(f);
        var shift = await PostAsync<ShiftItem>(f, "/shifts", Shift() with { StartTime = "22:00", EndTime = "06:00" });
        await PostAsync<ShiftAssignmentItem>(f, $"/employees/{employee}/assignments", new AssignmentInput(shift.Id, "2026-01-01", null));
        using var overlap = await f.Browser.PostAsync(Base + $"/shifts/{shift.Id}/revisions", Shift("2026-12-01", shift.Version) with { StartTime = "05:00", EndTime = "13:00" });
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        Assert.Equal(1, await f.ScalarAsync<int>("SELECT COUNT(*) FROM scheduling.ShiftRevisions WHERE OrganizationId=@Org;"));
        var allowed = await PostAsync<ShiftItem>(f, $"/shifts/{shift.Id}/revisions", Shift("2026-12-01", shift.Version) with { StartTime = "06:00", EndTime = "14:00" });
        Assert.Equal(2, allowed.Revisions.Length);
    }
}
