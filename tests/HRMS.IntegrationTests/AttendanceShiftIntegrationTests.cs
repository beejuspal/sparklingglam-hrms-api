using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.Attendance;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

public sealed class AttendanceShiftIntegrationTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task IndependentOrganizationsCanClockConcurrentlyWithoutReadingEachOthersLockedRows()
    {
        var fixtures = new List<(AuthFixture Data, Clock Time)>();
        try
        {
            for (var index = 0; index < 6; index++)
            {
                var time = new Clock(DateTime.UtcNow.Date.AddHours(11).AddMinutes(15)); // 17:00 Nepal: check-out opens, closes at 17:05
                fixtures.Add((await Fixture(time), time));
            }
            for (var day = 0; day < 3; day++)
            {
                await Task.WhenAll(fixtures.Select(async fixture =>
                {
                    var opened = await Action(fixture.Data, "check-in");
                    fixture.Time.Value = fixture.Time.Value.AddMinutes(1);
                    var closed = await Action(fixture.Data, "check-out");
                    Assert.Equal(opened.Id, closed.Id);
                    fixture.Time.Value = fixture.Time.Value.AddDays(1);
                }));
            }
        }
        finally { foreach (var fixture in fixtures) await fixture.Data.DisposeAsync(); }
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AssignedShiftGatesClockingAndRetainsSnapshotWhenRevisionChanges()
    {
        var time = new Clock(DateTime.UtcNow.Date.AddHours(3)); // 08:45 Nepal
        await using var f = await Fixture(time);
        await Assign(f, time.GetUtcNow().Date, "10:00", "18:00");
        Assert.False((await Current(f)).CanCheckIn);
        using var denied = await f.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        time.Value = time.Value.Date.AddHours(4).AddMinutes(15); // 10:00 Nepal
        var record = await Action(f, "check-in");
        Assert.Equal("Day shift", (await Current(f)).ShiftName);
        // Simulate a subsequent policy revision; the realized record must retain its original window.
        await f.ExecuteAsync("UPDATE scheduling.ShiftRevisions SET EndTime='19:00' WHERE OrganizationId=@Org;");
        time.Value = time.Value.Date.AddHours(12).AddMinutes(15); // original 18:00
        var current = await Current(f);
        Assert.True(current.CanCheckOut); Assert.Equal("18:00", current.OfficeEndTime);
        var closed = await Action(f, "check-out");
        Assert.Equal(record.Id, closed.Id); Assert.Equal("Unclassified", closed.Classification);
        using var duplicate = await f.Browser.PostAsync("/api/v1/attendance/check-in", new { }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OvernightCheckInAfterMidnightBelongsToPreviousWorkingDate()
    {
        var date = DateTime.UtcNow.Date;
        var time = new Clock(date.AddHours(19).AddMinutes(15)); // next date 01:00 Nepal
        await using var f = await Fixture(time);
        await Assign(f, date.AddDays(-1), "22:00", "06:00");
        var current = await Current(f);
        Assert.True(current.CanCheckIn); Assert.Equal(date.ToString("yyyy-MM-dd"), current.WorkingDate);
        var opened = await Action(f, "check-in");
        Assert.Equal(date.ToString("yyyy-MM-dd"), opened.WorkingDate);
        Assert.False((await Current(f)).CanCheckOut);
        time.Value = date.AddDays(1).AddMinutes(15); // 06:00 Nepal
        Assert.True((await Current(f)).CanCheckOut);
        Assert.Equal("Complete", (await Action(f, "check-out")).Completeness);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task UnassignedEmployeeKeepsConfiguredOfficeHours()
    {
        var time = new Clock(DateTime.UtcNow.Date.AddHours(3));
        await using var f = await Fixture(time);
        var current = await Current(f);
        Assert.False(current.CanCheckIn); Assert.Null(current.ShiftName);
        Assert.Equal("09:00", current.OfficeStartTime); Assert.Equal("17:00", current.OfficeEndTime);
        time.Value = time.Value.Date.AddHours(3).AddMinutes(15);
        Assert.True((await Current(f)).CanCheckIn);
    }

    private static async Task<AuthFixture> Fixture(Clock time)
    {
        var f = await AuthFixture.CreateAsync(services =>
            services.AddScoped<AttendanceService>(p => new(p.GetRequiredService<SqlConnectionFactory>(), p.GetRequiredService<IOptions<AuthOptions>>(), time, p.GetRequiredService<AttendanceScheduleResolver>())));
        await f.ExecuteAsync("""
            DECLARE @Employee uniqueidentifier=NEWID();
            INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Employee,@Org,@User,@Code,'Shift','Employee',@Email,'2000-01-01','Active');
            UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@User;
            """, new { User = f.UserId, Code = f.UserId.ToString("N"), f.Email });
        await f.LoginAsync(); return f;
    }
    private static Task Assign(AuthFixture f, DateTime date, string start, string end) => f.ExecuteAsync("""
        DECLARE @Shift uniqueidentifier=NEWID(),@Revision uniqueidentifier=NEWID();
        INSERT scheduling.WorkShifts(Id,OrganizationId,Code,Name) VALUES(@Shift,@Org,'DAY','Day shift');
        INSERT scheduling.ShiftRevisions(Id,OrganizationId,ShiftId,Name,EffectiveFrom,TimeZoneId,StartTime,EndTime,WorkingDaysMask,GraceMinutes,FullDayMinutes,HalfDayMinutes,OvertimeEligible,OptionalHolidayQuota,IsActive,CreatedByUserId)
        VALUES(@Revision,@Org,@Shift,'Day shift',@Date,'Asia/Kathmandu',@Start,@End,127,0,480,240,0,0,1,@User);
        INSERT scheduling.EmployeeShiftAssignments(Id,OrganizationId,EmployeeId,ShiftId,EffectiveFrom,CreatedByUserId)
        SELECT NEWID(),@Org,EmployeeId,@Shift,@Date,@User FROM auth.Users WHERE OrganizationId=@Org AND Id=@User;
        """, new { Date = date, Start = start, End = end, User = f.UserId });
    private static async Task<AttendanceCurrent> Current(AuthFixture f)
    {
        using var response = await f.Browser.GetAsync("/api/v1/attendance/current");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<AttendanceCurrent>())!;
    }
    private static async Task<AttendanceItem> Action(AuthFixture f, string action)
    {
        using var response = await f.Browser.PostAsync("/api/v1/attendance/" + action, new { }, Guid.NewGuid().ToString());
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.StatusCode == HttpStatusCode.OK ? null : await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AttendanceItem>())!;
    }
    private sealed class Clock(DateTime value) : TimeProvider
    {
        public DateTime Value { get; set; } = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        public override DateTimeOffset GetUtcNow() => new(Value, TimeSpan.Zero);
    }
}
