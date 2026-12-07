using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.Leave;
using Microsoft.Data.SqlClient;

namespace HRMS.Api.Features.Leave;

public sealed partial class SimpleLeaveService
{
    private const string Columns = "r.Id,r.EmployeeId,e.EmployeeCode,e.FirstName+' '+e.LastName EmployeeName,r.StartDate,r.EndDate,r.DayPart,r.RequestedDays,r.WorkingDays,r.Reason,r.Status,r.AssignedApproverUserId,r.AttachmentId,r.WarningsJson,r.PayloadHash,r.DecisionAtUtc,r.DecisionByUserId,r.Remarks,r.CreatedAtUtc,r.Version,r.FinalActionVersion,r.LastAction,r.LeaveTypeId,t.Name LeaveTypeName";
    private const string RequestJoin = "[leave].SimpleRequests r JOIN people.Employees e ON e.OrganizationId=r.OrganizationId AND e.Id=r.EmployeeId LEFT JOIN [leave].Types t ON t.OrganizationId=r.OrganizationId AND t.Id=r.LeaveTypeId";
    private const string TeamPredicate = "EXISTS(SELECT 1 FROM people.EmployeeManagerAssignments m WHERE m.OrganizationId=r.OrganizationId AND m.EmployeeId=r.EmployeeId AND m.ManagerEmployeeId=@Employee AND m.EffectiveFrom<=@Today AND (m.EffectiveTo IS NULL OR m.EffectiveTo>@Today))";

    public async Task<LeaveRequestItem> CreateAsync(MeResponse me, LeaveRequestInput input, CancellationToken ct)
    {
        Require(me, "leave.request.create"); var employee = Own(me); var reason = Text(input.Reason);
        if (!Guid.TryParse(input.IdempotencyKey, out var key) || key == Guid.Empty || input.LeaveTypeId is null || input.LeaveTypeId == Guid.Empty) throw PeopleFailure.Invalid();
        var payload = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { input.StartDate, input.EndDate, input.DayPart, Reason = reason, input.AttachmentId, input.LeaveTypeId }, Json)));
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        await LeaveGate.LockEmployeeAsync(c, tx, Org, employee, ct);
        var replay = await c.QuerySingleOrDefaultAsync<RequestRow>(Cmd($"SELECT {Columns} FROM {RequestJoin} WHERE r.OrganizationId=@Org AND r.EmployeeId=@Employee AND r.IdempotencyKey=@Key;", new { Org, Employee = employee, Key = key }, tx, ct));
        if (replay is not null)
        {
            if (replay.PayloadHash != payload) throw PeopleFailure.Conflict("This request key was used with different leave values.");
            await tx.CommitAsync(ct); return replay.Item();
        }
        var resolved = await ResolveQuoteAsync(c, tx, me, new(input.StartDate, input.EndDate, input.DayPart, input.LeaveTypeId), ct);
        if (resolved.Quote.ExceedsBalance && resolved.BlockWhenExceeded) throw new PeopleFailure("leave_balance_exceeded", 409, "This request is more than the remaining yearly leave balance.");
        if (input.AttachmentId.HasValue && await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM [leave].EvidenceFiles WHERE OrganizationId=@Org AND Id=@Attachment AND OwnerEmployeeId=@Employee AND CreatedByUserId=@User;", new { Org, Attachment = input.AttachmentId, Employee = employee, User = me.Id }, tx, ct)) != 1) throw PeopleFailure.Missing();
        foreach (var day in resolved.Quote.Days)
            if (await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM [leave].SimpleRequestDays WHERE OrganizationId=@Org AND EmployeeId=@Employee AND BusinessDate=@Date AND IsBlocking=1 AND (DayPart='Full' OR @Part='Full' OR DayPart=@Part);", new { Org, Employee = employee, Date = Date(day.Date), Part = day.DayPart }, tx, ct)) > 0)
                throw PeopleFailure.Conflict("The requested dates overlap a pending or approved full/half-day leave request.");
        var id = Guid.NewGuid(); var manager = resolved.Reviewers.Where(row => row.IsManager).Select(row => (Guid?)row.Id).FirstOrDefault();
        await c.ExecuteAsync(Cmd("""
            INSERT [leave].SimpleRequests(Id,OrganizationId,EmployeeId,LeaveTypeId,StartDate,EndDate,DayPart,RequestedDays,WorkingDays,Reason,Status,AssignedApproverUserId,AttachmentId,WarningsJson,IdempotencyKey,PayloadHash,CreatedAtUtc,UpdatedAtUtc)
            VALUES(@Id,@Org,@Employee,@Type,@From,@To,@Part,@Requested,@Working,@Reason,'Pending',@Manager,@Attachment,@Warnings,@Key,@Payload,@Now,@Now);
            """, new { Id = id, Org, Employee = employee, Type = input.LeaveTypeId, From = Date(input.StartDate), To = Date(input.EndDate), Part = input.DayPart, Requested = resolved.Quote.RequestedDays, Working = resolved.Quote.WorkingDays, Reason = reason, Manager = manager, Attachment = input.AttachmentId, Warnings = JsonSerializer.Serialize(resolved.Quote.Warnings, Json), Key = key, Payload = payload, Now }, tx, ct));
        for (var index = 0; index < resolved.Quote.Days.Length; index++)
        {
            var day = resolved.Quote.Days[index];
            await c.ExecuteAsync(Cmd("INSERT [leave].SimpleRequestDays(Id,OrganizationId,RequestId,EmployeeId,BusinessDate,DayPart,RequestedUnits,WorkingUnits,CalendarKind,CalendarSnapshotJson,IsBlocking) VALUES(NEWID(),@Org,@Request,@Employee,@Date,@Part,@Requested,@Working,@Kind,@Snapshot,1);", new { Org, Request = id, Employee = employee, Date = Date(day.Date), Part = day.DayPart, Requested = day.RequestedUnits, Working = day.WorkingUnits, Kind = day.CalendarKind, Snapshot = resolved.Snapshots[index] }, tx, ct));
        }
        await HistoryAsync(c, tx, id, me.Id, "Submitted", null, ct);
        foreach (var reviewer in resolved.Reviewers) await notifications.QueueAsync(c, tx, Org, id, reviewer.Id, $"simple:{id:N}:submitted", ct);
        var result = (await FindAsync(c, tx, id, ct)).Item(); await tx.CommitAsync(ct); return result;
    }

    public async Task<LeaveRequestPage> ListAsync(MeResponse me, string scope, string? status, int page, int size, CancellationToken ct)
    {
        if (page is < 1 or > 100000 || size is < 1 or > 100 || (status is not null && status is not ("Pending" or "Approved" or "Rejected" or "Cancelled"))) throw PeopleFailure.Invalid();
        var predicate = scope switch
        {
            "own" when OwnRead(me) && me.EmployeeId.HasValue => "r.EmployeeId=@Employee",
            "all" when GlobalRead(me) => "1=1",
            "team" when Can(me, "leave.read.team") && me.EmployeeId.HasValue => TeamPredicate,
            "assigned" when Can(me, "leave.request.approve") && GlobalRead(me) => "r.EmployeeId<>COALESCE(@Employee,'00000000-0000-0000-0000-000000000000') AND NOT EXISTS(SELECT 1 FROM people.Employees owner WHERE owner.OrganizationId=r.OrganizationId AND owner.Id=r.EmployeeId AND owner.UserId=@User)",
            "assigned" when Can(me, "leave.request.approve") && Can(me, "leave.read.team") && me.EmployeeId.HasValue => TeamPredicate + " AND r.EmployeeId<>@Employee",
            _ => throw new PeopleFailure("forbidden", 403, "You do not have access to this leave view.")
        };
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var args = new { Org, Employee = me.EmployeeId, User = me.Id, Today = await TodayAsync(c, tx, ct), Status = status, Skip = (page - 1) * size, Size = size };
        var count = await c.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM {RequestJoin} WHERE r.OrganizationId=@Org AND ({predicate}) AND (@Status IS NULL OR r.Status=@Status);", args, tx, ct));
        var rows = (await c.QueryAsync<RequestRow>(Cmd($"SELECT {Columns} FROM {RequestJoin} WHERE r.OrganizationId=@Org AND ({predicate}) AND (@Status IS NULL OR r.Status=@Status) ORDER BY r.CreatedAtUtc DESC,r.Id OFFSET @Skip ROWS FETCH NEXT @Size ROWS ONLY;", args, tx, ct))).ToArray();
        var items = rows.Select(row => row.Item(GlobalRead(me) || (row.EmployeeId == me.EmployeeId && OwnRead(me)) || (Can(me, "leave.request.approve") && scope is "team" or "assigned"))).ToArray();
        await tx.CommitAsync(ct); return new(items, count, page, size);
    }

    public async Task<LeaveRequestDetail> DetailAsync(MeResponse me, Guid id, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var row = await FindAsync(c, tx, id, ct); await RequireReadAsync(c, tx, me, row.EmployeeId, ct);
        var privateInfo = await PrivateAsync(c, tx, me, row.EmployeeId, ct);
        if (!privateInfo) throw PeopleFailure.Missing();
        var days = (await c.QueryAsync<LeaveQuoteDay>(Cmd("SELECT CONVERT(varchar(10),BusinessDate,23) [Date],DayPart,RequestedUnits,WorkingUnits,CalendarKind FROM [leave].SimpleRequestDays WHERE OrganizationId=@Org AND RequestId=@Id ORDER BY BusinessDate;", new { Org, Id = id }, tx, ct))).ToArray();
        var history = (await c.QueryAsync<LeaveHistoryItem>(Cmd("SELECT Id,ActorUserId,Action,Remarks,CreatedAtUtc FROM [leave].SimpleHistory WHERE OrganizationId=@Org AND RequestId=@Id ORDER BY CreatedAtUtc,Id;", new { Org, Id = id }, tx, ct))).Select(item => item with { CreatedAtUtc = DateTime.SpecifyKind(item.CreatedAtUtc, DateTimeKind.Utc), Remarks = privateInfo ? item.Remarks : null }).ToArray();
        await tx.CommitAsync(ct); return new(row.Item(privateInfo), days, history);
    }

    public async Task<ApprovedLeaveDay[]> ApprovedDaysAsync(MeResponse me, Guid employee, string fromText, string toText, CancellationToken ct)
    {
        var from = Date(fromText); var to = Date(toText); if (to < from || (to - from).Days > 365) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct); await RequireReadAsync(c, tx, me, employee, ct);
        var rows = (await c.QueryAsync<ApprovedLeaveDay>(Cmd("SELECT CONVERT(varchar(10),d.BusinessDate,23) [Date],d.DayPart,d.RequestedUnits Units,COALESCE(t.Name,'Leave') LeaveTypeName,COALESCE(t.IsPaid,CAST(1 AS bit)) IsPaid,r.Id RequestId FROM [leave].SimpleRequestDays d JOIN [leave].SimpleRequests r ON r.OrganizationId=d.OrganizationId AND r.Id=d.RequestId LEFT JOIN [leave].Types t ON t.OrganizationId=r.OrganizationId AND t.Id=r.LeaveTypeId WHERE d.OrganizationId=@Org AND d.EmployeeId=@Employee AND d.BusinessDate BETWEEN @From AND @To AND r.Status='Approved' ORDER BY d.BusinessDate,d.DayPart;", new { Org, Employee = employee, From = from, To = to }, tx, ct))).ToArray();
        await tx.CommitAsync(ct); return rows;
    }
    private async Task<RequestRow> FindAsync(SqlConnection c, DbTransaction tx, Guid id, CancellationToken ct) =>
        await c.QuerySingleOrDefaultAsync<RequestRow>(Cmd($"SELECT {Columns} FROM {RequestJoin} WHERE r.OrganizationId=@Org AND r.Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();

    private sealed class RequestRow
    {
        public Guid Id { get; set; }
        public Guid EmployeeId { get; set; }
        public string EmployeeCode { get; set; } = ""; public string EmployeeName { get; set; } = "";
        public DateTime StartDate { get; set; }
        public DateTime EndDate { get; set; }
        public string DayPart { get; set; } = ""; public decimal RequestedDays { get; set; }
        public decimal? WorkingDays { get; set; }
        public string Reason { get; set; } = ""; public string Status { get; set; } = ""; public Guid? AssignedApproverUserId { get; set; }
        public Guid? AttachmentId { get; set; }
        public string WarningsJson { get; set; } = "[]"; public string PayloadHash { get; set; } = ""; public DateTime? DecisionAtUtc { get; set; }
        public Guid? DecisionByUserId { get; set; }
        public string? Remarks { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public byte[] Version { get; set; } = []; public byte[]? FinalActionVersion { get; set; }
        public string? LastAction { get; set; }
        public Guid? LeaveTypeId { get; set; }
        public string? LeaveTypeName { get; set; }
        public LeaveRequestItem Item(bool privateInfo = true) => new(Id, EmployeeId, EmployeeCode, EmployeeName, Day(StartDate), Day(EndDate), DayPart, RequestedDays, WorkingDays,
            privateInfo ? Reason : "", Status, AssignedApproverUserId, privateInfo ? AttachmentId : null, Convert.ToBase64String(Version), DateTime.SpecifyKind(CreatedAtUtc, DateTimeKind.Utc),
            DecisionAtUtc is { } decided ? DateTime.SpecifyKind(decided, DateTimeKind.Utc) : null, DecisionByUserId, privateInfo ? Remarks : null, JsonSerializer.Deserialize<string[]>(WarningsJson, Json) ?? [], LeaveTypeId, LeaveTypeName);
    }
}
