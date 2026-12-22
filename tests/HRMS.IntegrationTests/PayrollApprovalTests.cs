using Dapper;
using HRMS.Api.Features.Audit;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.Leave;
using HRMS.Api.Features.Payroll;
using HRMS.Api.Features.People;
using HRMS.Api.Features.Scheduling;
using HRMS.Infrastructure.Authentication;
using HRMS.Infrastructure.Database;
using HRMS.Infrastructure.LeaveNotifications;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace HRMS.IntegrationTests;

/// <summary>Payroll approval rules against the dedicated test database: no self-approval, draft-only edits and period locking.</summary>
public sealed class PayrollApprovalTests
{
    // Chaitra 2082 is in the past, so no day counts as future. FY 2082/83.
    private const int Year = 2082, Month = 12;

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task FutureMonthsAreRefusedAndOpenMonthsCannotBeSubmittedOrApproved()
    {
        var f = await Fixture.CreateAsync();
        var (from, to) = HRMS.Infrastructure.Payroll.NepalFiscalYear.Month(Year, Month);
        var kathmandu = TimeSpan.FromMinutes(345);
        DateTimeOffset Local(DateOnly day, int hour, int minute) => new(day.ToDateTime(new TimeOnly(hour, minute)), kathmandu);

        f.Clock.Now = Local(from, 0, 0).AddMinutes(-1); // 23:59 on the last day of the previous month
        var future = await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default));
        Assert.Equal(409, future.Status);

        f.Clock.Now = Local(from, 0, 0); // first minute of the month: drafting is allowed
        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        Assert.False(run.Run.MonthEnded);
        await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.CreateRunAsync(f.Hr, new(Year + 1, 1), default));

        f.Clock.Now = Local(to, 23, 59); // last minute of the month
        var early = await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default));
        Assert.Equal(409, early.Status);

        Assert.False((await f.Payroll.RunAsync(f.Hr, run.Run.Id, default)).Run.NeedsRecalculation); // still inside the month

        f.Clock.Now = Local(to.AddDays(1), 0, 0); // the month is over; the draft was calculated inside it
        run = await f.Payroll.RunAsync(f.Hr, run.Run.Id, default);
        Assert.True(run.Run.NeedsRecalculation);
        var stale = await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default));
        Assert.Equal(("payroll_recalculation_required", 409), (stale.Code, stale.Status));
        run = await f.Payroll.RecalculateAsync(f.Hr, run.Run.Id, new(run.Run.Version), default);
        Assert.True(run.Run.MonthEnded);
        Assert.False(run.Run.NeedsRecalculation);
        run = await f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default);

        f.Clock.Now = Local(to, 12, 0); // a clock that has gone back still cannot approve an open month
        await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Approve", new(run.Run.Version), default));
        f.Clock.Now = Local(to.AddDays(1), 0, 1);
        Assert.Equal("Approved", (await f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Approve", new(run.Run.Version), default)).Run.Status);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task SubmitterCannotApproveAndAnotherApproverCan()
    {
        var f = await Fixture.CreateAsync();
        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        Assert.Single(run.Lines);
        Assert.Equal(40_000m, run.Lines[0].EarnedBasic);
        Assert.Contains(run.Run.Warnings, warning => warning.Contains("No income tax slabs", StringComparison.Ordinal));
        run = await f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default);
        var self = await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Approve", new(run.Run.Version), default));
        Assert.Equal(403, self.Status);
        var approved = await f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Approve", new(run.Run.Version), default);
        Assert.Equal("Approved", approved.Run.Status);
        Assert.Equal(f.Admin.Id, approved.Run.ApprovedByUserId);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task OnlyDraftsCanBeRecalculatedAndRejectionReturnsToDraft()
    {
        var f = await Fixture.CreateAsync();
        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        run = await f.Payroll.SetFestivalAsync(f.Hr, run.Run.Id, f.Employee, new(run.Run.Version, true, null), default);
        Assert.Equal(40_000m, run.Lines[0].Festival);
        Assert.Equal(80_000m, run.Lines[0].Gross);
        run = await f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default);
        var recalc = await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.RecalculateAsync(f.Hr, run.Run.Id, new(run.Run.Version), default));
        Assert.Equal(409, recalc.Status);
        await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Reject", new(run.Run.Version), default)); // remarks required
        run = await f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Reject", new(run.Run.Version, "Check overtime"), default);
        Assert.Equal("Draft", run.Run.Status);
        run = await f.Payroll.RecalculateAsync(f.Hr, run.Run.Id, new(run.Run.Version), default);
        Assert.True(run.Lines[0].IncludeFestival);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ApprovedPayrollLocksLeaveApprovalAndEmployeeSeesPayslip()
    {
        var f = await Fixture.CreateAsync();
        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        run = await f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default);
        Assert.Empty(await f.Payroll.MyPayslipsAsync(f.Staff, default));
        run = await f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Approve", new(run.Run.Version), default);

        var request = await f.PendingLeaveAsync(DateTime.Parse(run.Run.FromDate, System.Globalization.CultureInfo.InvariantCulture));
        var locked = await Assert.ThrowsAsync<PeopleFailure>(() => f.Leave.DecideAsync(f.Admin, request.Id, "Approve", new(request.Version), default));
        Assert.Equal("payroll_period_locked", locked.Code);

        var slips = await f.Payroll.MyPayslipsAsync(f.Staff, default);
        var slip = Assert.Single(slips);
        var detail = await f.Payroll.PayslipAsync(f.Staff, slip.LineId, default);
        Assert.Equal(40_000m, detail.Line.Net);
        await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.PayslipAsync(f.Outsider, slip.LineId, default));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task ApprovalQueuesOnePayslipEmailAndTheCsvExportListsBankDetails()
    {
        var f = await Fixture.CreateAsync();
        await f.SqlAsync("UPDATE people.Employees SET PanNumber='123456789',SsfNumber='555',BankName=N'=Test Bank',BankAccountName=N'Pay Test',BankAccountNumber='0011223344' WHERE OrganizationId=@Org AND Id=@Employee;");
        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        run = await f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default);
        Assert.Equal(0, await f.CountAsync("SELECT COUNT(*) FROM notify.PayslipEmailOutbox WHERE OrganizationId=@Org;"));
        run = await f.Payroll.TransitionAsync(f.Admin, run.Run.Id, "Approve", new(run.Run.Version), default);
        Assert.Equal(1, await f.CountAsync("SELECT COUNT(*) FROM notify.PayslipEmailOutbox WHERE OrganizationId=@Org AND Status='Pending';"));

        var file = await f.Payroll.ExportRunAsync(f.Hr, run.Run.Id, default);
        Assert.Equal("payroll-2082-12.csv", file.FileName);
        var text = System.Text.Encoding.UTF8.GetString(file.Content);
        Assert.StartsWith("\uFEFFEmployee code,Employee,PAN", text, StringComparison.Ordinal);
        Assert.Contains("PAY-1,Pay Test,123456789,555,'=Test Bank,Pay Test,0011223344,", text, StringComparison.Ordinal);
        var denied = await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.ExportRunAsync(f.Staff, run.Run.Id, default));
        Assert.Equal(403, denied.Status);

        var superAdmin = new MeResponse(Guid.NewGuid(), null, "Super", "super@example.invalid", [], ["users.manage"], f.Hr.Session);
        var log = await f.Audit.ListAsync(superAdmin, "Payroll", null, null, 1, default);
        Assert.Equal(["Approved", "Created", "Submitted"], log.Items.Select(item => item.Action).Order().ToArray());
        Assert.All(log.Items, item => Assert.Equal("Payroll", item.Source));
        Assert.Equal(403, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Audit.ListAsync(f.Hr, null, null, null, 1, default))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Audit.ListAsync(superAdmin, "Nope", null, null, 1, default))).Status);
        Assert.Empty((await f.Audit.ListAsync(superAdmin, "Payroll", "2001-01-01", "2001-01-02", 1, default)).Items);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task PaidDaysAdjustmentSurvivesRecalculationAndTheGoLiveDateLocksAfterSubmit()
    {
        var f = await Fixture.CreateAsync();
        Assert.Null((await f.Payroll.GoLiveAsync(f.Hr, default)).Date);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.SetGoLiveAsync(f.Hr, new("not-a-date"), default))).Status);
        Assert.Equal(403, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.SetGoLiveAsync(f.Staff, new("2026-01-01"), default))).Status);
        Assert.Equal("2026-01-01", (await f.Payroll.SetGoLiveAsync(f.Hr, new("2026-01-01"), default)).Date);

        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        var before = run.Lines.Single().PaidDays;
        Assert.True(before >= 1);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.AdjustPaidDaysAsync(f.Hr, run.Run.Id, f.Employee, new(run.Run.Version, -1, " "), default))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.AdjustPaidDaysAsync(f.Hr, run.Run.Id, f.Employee, new(run.Run.Version, -1.3m, "x"), default))).Status);
        run = await f.Payroll.AdjustPaidDaysAsync(f.Hr, run.Run.Id, f.Employee, new(run.Run.Version, -1, "Joined after the first day"), default);
        Assert.Equal(before - 1, run.Lines.Single().PaidDays);
        Assert.Equal(-1, run.Lines.Single().AdjustmentDays);
        run = await f.Payroll.RecalculateAsync(f.Hr, run.Run.Id, new(run.Run.Version), default);
        Assert.Equal(before - 1, run.Lines.Single().PaidDays);
        Assert.Contains(run.History, item => item.Action == "PaidDaysAdjusted");
        run = await f.Payroll.AdjustPaidDaysAsync(f.Hr, run.Run.Id, f.Employee, new(run.Run.Version, 0, null), default);
        Assert.Equal(before, run.Lines.Single().PaidDays);

        run = await f.Payroll.TransitionAsync(f.Hr, run.Run.Id, "Submit", new(run.Run.Version), default);
        Assert.Equal(409, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.AdjustPaidDaysAsync(f.Hr, run.Run.Id, f.Employee, new(run.Run.Version, -1, "late"), default))).Status);
        Assert.Equal(409, (await Assert.ThrowsAsync<PeopleFailure>(() => f.Payroll.SetGoLiveAsync(f.Hr, new("2026-02-01"), default))).Status);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task PaymentDetailsAreValidatedSavedAndShownOnlyToHrAndTheEmployee()
    {
        var f = await Fixture.CreateAsync();
        var reader = new MeResponse(Guid.NewGuid(), null, "HR", "hr@example.invalid", [], ["employees.read"], f.Hr.Session);
        var item = await f.People.GetEmployeeAsync(reader, f.Employee, default);
        Assert.Null(item.Payment!.PanNumber);
        EmployeeInput Input(PaymentDetails pay) => new(item.EmployeeCode, item.FirstName, item.LastName, item.WorkEmail, null, item.JoiningDate, null, "Active", item.Version, null, pay);
        var bad = await Assert.ThrowsAsync<PeopleFailure>(() => f.People.SaveEmployeeAsync(f.Employee, Input(new("12AB", null, null, null, null)), f.Hr.Id, default));
        Assert.Equal(400, bad.Status);
        var saved = await f.People.SaveEmployeeAsync(f.Employee, Input(new("123456789", "777", "Nepal Bank", "Pay Test", "00AB12")), f.Hr.Id, default);
        Assert.Equal(400, (await Assert.ThrowsAsync<PeopleFailure>(() => f.People.SaveEmployeeAsync(f.Employee, Input(new(null, null, null, null, "00AB-12")), f.Hr.Id, default))).Status);
        Assert.Equal(new PaymentDetails("123456789", "777", "Nepal Bank", "Pay Test", "00AB12"), saved.Payment);

        var self = new MeResponse(f.Staff.Id, f.Employee, "Staff", "staff@example.invalid", [], ["employees.read.own"], f.Hr.Session);
        Assert.Equal("123456789", (await f.People.GetEmployeeAsync(self, f.Employee, default)).Payment!.PanNumber);
        var manager = new MeResponse(Guid.NewGuid(), Guid.NewGuid(), "Boss", "boss@example.invalid", [], ["employees.read.team"], f.Hr.Session);
        await Assert.ThrowsAsync<PeopleFailure>(() => f.People.GetEmployeeAsync(manager, f.Employee, default));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task AllLeaveTypesShareOneYearlyPoolThatHrCanChange()
    {
        var f = await Fixture.CreateAsync();
        await f.ApprovedLeaveAsync("CL", new DateTime(2026, 1, 5), 5);
        await f.ApprovedLeaveAsync("SL", new DateTime(2026, 2, 2), 4);

        var balance = Assert.Single(await f.Leave.BalancesAsync(f.Staff, f.Employee, "2026-01-05", default));
        Assert.Equal(2082, balance.FiscalYear);
        Assert.Equal((12m, 9m, 3m), (balance.Entitlement, balance.Used, balance.Remaining));
        Assert.Equal([("Casual Leave", 5m), ("Sick Leave", 4m)], balance.ByType.Select(item => (item.Name, item.Used)).ToArray());

        await Assert.ThrowsAsync<PeopleFailure>(() => f.Leave.UpdateAllowanceAsync(f.Staff, new(20, ""), default));
        var allowance = await f.Leave.AllowanceAsync(default);
        allowance = await f.Leave.UpdateAllowanceAsync(f.Hr, new(15, allowance.Version), default);
        Assert.Equal(15m, allowance.YearlyDays);
        var stale = await Assert.ThrowsAsync<PeopleFailure>(() => f.Leave.UpdateAllowanceAsync(f.Hr, new(16, ""), default));
        Assert.Equal(409, stale.Status);
        Assert.Equal(6m, Assert.Single(await f.Leave.BalancesAsync(f.Staff, f.Employee, "2026-01-05", default)).Remaining);
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task UnpaidLeaveSkipsThePoolAndPayrollDeductsUnpaidLeaveAndDaysWithoutCheckOut()
    {
        var f = await Fixture.CreateAsync();
        var (from, to) = HRMS.Infrastructure.Payroll.NepalFiscalYear.Month(Year, Month);
        var start = from.ToDateTime(TimeOnly.MinValue);
        var monthDays = to.DayNumber - from.DayNumber + 1;
        // Every day is a working day. Day 0: checked in, never checked out. Day 1: nothing. Days 2-3: Casual. Day 4: Unpaid. Rest: attended.
        await f.RunAsync($"""
            DECLARE @Shift uniqueidentifier=NEWID();
            INSERT scheduling.WorkShifts(Id,OrganizationId,Code,Name) VALUES(@Shift,'{f.Org}','ALL','All days');
            INSERT scheduling.ShiftRevisions(Id,OrganizationId,ShiftId,Name,EffectiveFrom,TimeZoneId,StartTime,EndTime,WorkingDaysMask,GraceMinutes,FullDayMinutes,HalfDayMinutes,OvertimeEligible,OptionalHolidayQuota,IsActive,CreatedByUserId)
            VALUES(NEWID(),'{f.Org}',@Shift,'All days','2000-01-01','Asia/Kathmandu','09:00','17:00',127,0,480,240,0,0,1,'{f.Hr.Id}');
            INSERT scheduling.EmployeeShiftAssignments(Id,OrganizationId,EmployeeId,ShiftId,EffectiveFrom,CreatedByUserId) VALUES(NEWID(),'{f.Org}','{f.Employee}',@Shift,'2000-01-01','{f.Hr.Id}');
            INSERT attendance.AttendanceRecords(Id,OrganizationId,EmployeeId,WorkingDate,TimeZoneId,Completeness)
            SELECT NEWID(),'{f.Org}','{f.Employee}',DATEADD(day,n.value,'{start:yyyy-MM-dd}'),'Asia/Kathmandu',CASE WHEN n.value=0 THEN 'Open' ELSE 'Complete' END
            FROM GENERATE_SERIES(0,{monthDays - 1}) n WHERE n.value NOT IN (1,2,3,4);
            """);
        await f.ApprovedLeaveAsync("CL", start.AddDays(2), 2);
        await f.ApprovedLeaveAsync("UL", start.AddDays(4), 1);

        var balance = Assert.Single(await f.Leave.BalancesAsync(f.Staff, f.Employee, from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), default));
        Assert.Equal((2m, 10m), (balance.Used, balance.Remaining));
        Assert.Contains(balance.ByType, item => item.Name == "Unpaid Leave" && !item.IsPaid && item.Used == 1m);

        var run = await f.Payroll.CreateRunAsync(f.Hr, new(Year, Month), default);
        var line = Assert.Single(run.Lines);
        Assert.Equal((monthDays - 3m, 2m, 1m), (line.PaidDays, line.AbsentDays, line.UnpaidLeaveDays));
        Assert.Contains(line.Warnings, warning => warning.Contains("check-in but no check-out", StringComparison.Ordinal));
        Assert.Contains(line.Warnings, warning => warning.Contains("unpaid leave", StringComparison.Ordinal));
        Assert.Equal(decimal.Round(40_000m * (monthDays - 3) / monthDays, 2, MidpointRounding.AwayFromZero), line.EarnedBasic);

        // An approved correction closes the session; recalculating pays that day.
        await f.RunAsync($"UPDATE attendance.AttendanceRecords SET Completeness='Complete' WHERE OrganizationId='{f.Org}' AND WorkingDate='{start:yyyy-MM-dd}';");
        run = await f.Payroll.RecalculateAsync(f.Hr, run.Run.Id, new(run.Run.Version), default);
        Assert.Equal((monthDays - 2m, 1m), (run.Lines[0].PaidDays, run.Lines[0].AbsentDays));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task Migration0017LetsSuperAdminAndAdminHrApprovePayrollButNotFinance()
    {
        var f = await Fixture.CreateAsync();
        await f.AddRolesAsync("SuperAdmin", "AdminHR", "Finance");
        var name = typeof(HRMS.DbMigrator.MigrationRunner).Assembly.GetManifestResourceNames().Single(item => item.EndsWith("0017_AdminHrApprovesPayroll.sql", StringComparison.Ordinal));
        await using (var stream = typeof(HRMS.DbMigrator.MigrationRunner).Assembly.GetManifestResourceStream(name)!)
        using (var reader = new StreamReader(stream))
        {
            var script = await reader.ReadToEndAsync();
            foreach (var batch in System.Text.RegularExpressions.Regex.Split(script, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline).Where(text => text.Trim().Length > 0))
                await f.RunAsync(batch);
        }
        Assert.Equal(["AdminHR", "SuperAdmin"], await f.RolesWithAsync("payroll.approve"));
    }

    private sealed class Fixture
    {
        private readonly string connection;
        private readonly Guid org = Guid.NewGuid();
        public Guid Org => org;
        public Guid Employee { get; } = Guid.NewGuid();
        public MeResponse Hr { get; }
        public MeResponse Admin { get; }
        public MeResponse Staff { get; }
        public MeResponse Outsider { get; }
        public PayrollService Payroll { get; }
        public TestClock Clock { get; } = new();
        public SimpleLeaveService Leave { get; }
        public PeopleService People { get; }
        public AuditService Audit { get; }

        private Fixture(string connection)
        {
            this.connection = connection;
            var session = new SessionInfo(Guid.NewGuid(), DateTime.UtcNow, DateTime.UtcNow.AddHours(1), "Otp");
            string[] all = ["salary.manage", "payroll.approve", "leave.manage", "leave.read.all", "leave.request.manage", "leave.request.approve"];
            Hr = new(Guid.NewGuid(), null, "HR", "hr@example.invalid", [], all, session);
            Admin = new(Guid.NewGuid(), null, "Admin", "admin@example.invalid", [], all, session);
            Staff = new(Guid.NewGuid(), Employee, "Staff", "staff@example.invalid", [], ["salary.read.own", "leave.request.create", "leave.read.own"], session);
            Outsider = new(Guid.NewGuid(), Guid.NewGuid(), "Other", "other@example.invalid", [], ["salary.read.own"], session);
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Hrms"] = connection }).Build();
            var connections = new SqlConnectionFactory(config);
            var options = Options.Create(new AuthOptions { OrganizationId = org });
            var scheduling = new SchedulingService(connections, options, TimeProvider.System);
            Payroll = new(connections, options, Clock, scheduling);
            Leave = new(connections, options, TimeProvider.System, scheduling, new LeaveNotificationOutbox(TimeProvider.System));
            People = new(connections, options, TimeProvider.System);
            Audit = new(connections, options);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var value = Environment.GetEnvironmentVariable("HRMS_TEST_CONNECTION_STRING")!;
            if (new SqlConnectionStringBuilder(value).InitialCatalog != "SparklingGlamHrms_Tests") throw new InvalidOperationException("Dedicated SQL test database required.");
            Assert.True(HRMS.DbMigrator.MigrationRunner.Build(value).PerformUpgrade().Successful, "Test database migration failed; diagnostics withheld.");
            var f = new Fixture(value);
            await f.ExecuteAsync("""
                INSERT org.Organizations(Id,Code,Name,TimeZoneId,Currency,Status) VALUES(@Org,CONVERT(varchar(36),@Org),'Payroll test','Asia/Kathmandu','NPR','Active');
                INSERT auth.Users(Id,OrganizationId,Email,NormalizedEmail,DisplayName,AccountKind,Status,IsEmploymentEligible) VALUES
                 (@Hr,@Org,CONCAT('hr-',@Org,'@example.invalid'),UPPER(CONCAT('hr-',@Org,'@example.invalid')),'HR','Administrator','Active',1),
                 (@Admin,@Org,CONCAT('admin-',@Org,'@example.invalid'),UPPER(CONCAT('admin-',@Org,'@example.invalid')),'Admin','Administrator','Active',1),
                 (@Staff,@Org,CONCAT('staff-',@Org,'@example.invalid'),UPPER(CONCAT('staff-',@Org,'@example.invalid')),'Staff','Employee','Active',1);
                INSERT people.Employees(Id,OrganizationId,UserId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
                VALUES(@Employee,@Org,@Staff,'PAY-1','Pay','Test',CONCAT('staff-',@Org,'@example.invalid'),'2000-01-01','Active');
                UPDATE auth.Users SET EmployeeId=@Employee WHERE OrganizationId=@Org AND Id=@Staff;
                INSERT payroll.FiscalYearSettings(OrganizationId,FiscalYear,SsfEmployeeRate,SsfEmployerRate,SsfExemptsFirstSlab) VALUES(@Org,2082,0.11,0.20,1);
                INSERT payroll.SalaryStructures(Id,OrganizationId,EmployeeId,EffectiveFrom,BasicMonthly,SsfEnrolled,CitMonthly,TaxStatus,CreatedByUserId)
                VALUES(NEWID(),@Org,@Employee,'2020-01-01',40000,0,0,'Single',@Hr);
                """);
            return f;
        }

        public async Task<(Guid Id, string Version)> PendingLeaveAsync(DateTime date)
        {
            var id = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT [leave].SimpleRequests(Id,OrganizationId,EmployeeId,StartDate,EndDate,DayPart,RequestedDays,Reason,Status,WarningsJson,IdempotencyKey,PayloadHash)
                VALUES(@Id,@Org,@Employee,@Date,@Date,'Full',1,'Test','Pending','[]',NEWID(),REPLICATE('a',64));
                """, new { Id = id, Date = date });
            await using var c = new SqlConnection(connection);
            var version = await c.ExecuteScalarAsync<byte[]>("SELECT Version FROM [leave].SimpleRequests WHERE Id=@Id;", new { Id = id });
            return (id, Convert.ToBase64String(version!));
        }

        public async Task ApprovedLeaveAsync(string typeCode, DateTime start, int days)
        {
            await ExecuteAsync("""
                INSERT [leave].Types(Id,OrganizationId,Code,Name,IsActive,ExceedPolicy,IsPaid)
                SELECT NEWID(),@Org,v.Code,v.Name,1,v.Policy,v.Paid FROM (VALUES('CL',N'Casual Leave','Block',1),('SL',N'Sick Leave','Block',1),('BL',N'Bereavement Leave','Warn',1),('UL',N'Unpaid Leave','Block',0)) v(Code,Name,Policy,Paid)
                WHERE NOT EXISTS(SELECT 1 FROM [leave].Types t WHERE t.OrganizationId=@Org AND t.Code=v.Code);
                INSERT [leave].SimpleRequests(Id,OrganizationId,EmployeeId,StartDate,EndDate,DayPart,RequestedDays,Reason,Status,WarningsJson,IdempotencyKey,PayloadHash,LeaveTypeId)
                SELECT @Id,@Org,@Employee,@Start,DATEADD(day,@Days-1,@Start),'Full',@Days,'Test','Approved','[]',NEWID(),REPLICATE('a',64),t.Id
                FROM [leave].Types t WHERE t.OrganizationId=@Org AND t.Code=@Code;
                INSERT [leave].SimpleRequestDays(Id,OrganizationId,RequestId,EmployeeId,BusinessDate,DayPart,RequestedUnits,WorkingUnits,CalendarKind,CalendarSnapshotJson,IsBlocking)
                SELECT NEWID(),@Org,@Id,@Employee,DATEADD(day,n.value,@Start),'Full',1,1,'Working','{}',1 FROM GENERATE_SERIES(0,@Days-1) n;
                """, new { Id = Guid.NewGuid(), Code = typeCode, Start = start, Days = days });
        }

        public async Task AddRolesAsync(params string[] codes)
        {
            foreach (var code in codes)
                await ExecuteAsync("INSERT auth.Roles(Id,OrganizationId,Code,Name) VALUES(NEWID(),@Org,@Code,@Code);", new { Code = code });
        }

        public Task SqlAsync(string sql) => ExecuteAsync(sql);

        public async Task<int> CountAsync(string sql)
        {
            await using var c = new SqlConnection(connection);
            return await c.ExecuteScalarAsync<int>(sql, new { Org = org });
        }

        public async Task RunAsync(string sql)
        {
            await using var c = new SqlConnection(connection);
            await c.ExecuteAsync(sql);
        }

        public async Task<string[]> RolesWithAsync(string permission)
        {
            await using var c = new SqlConnection(connection);
            return (await c.QueryAsync<string>("""
                SELECT r.Code FROM auth.Roles r JOIN auth.RolePermissions rp ON rp.OrganizationId=r.OrganizationId AND rp.RoleId=r.Id
                JOIN auth.Permissions p ON p.Id=rp.PermissionId WHERE r.OrganizationId=@Org AND p.Code=@Permission ORDER BY r.Code;
                """, new { Org = org, Permission = permission })).ToArray();
        }

        private async Task ExecuteAsync(string sql, object? extra = null)
        {
            await using var c = new SqlConnection(connection);
            var args = new DynamicParameters(extra);
            args.Add("Org", org); args.Add("Employee", Employee); args.Add("Hr", Hr.Id); args.Add("Admin", Admin.Id); args.Add("Staff", Staff.Id);
            await c.ExecuteAsync(sql, args);
        }
    }

    /// <summary>System time unless a test sets <see cref="Now"/>.</summary>
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset? Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now?.ToUniversalTime() ?? System.GetUtcNow();
    }
}
