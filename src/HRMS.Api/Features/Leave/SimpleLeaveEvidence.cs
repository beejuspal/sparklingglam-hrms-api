using System.Security.Cryptography;
using System.Text;
using Dapper;
using HRMS.Api.Features.Authentication;
using HRMS.Api.Features.People;
using HRMS.Infrastructure.EmployeePhotos;

namespace HRMS.Api.Features.Leave;

public sealed partial class SimpleLeaveService
{
    private const int EvidenceLimit = 1024 * 1024;
    public async Task<LeaveEvidenceItem> UploadAsync(MeResponse me, LeaveEvidenceInput input, CancellationToken ct)
    {
        Require(me, "leave.request.create"); var employee = Own(me); var name = Text(input.FileName, max: 150);
        if (name != Path.GetFileName(name) || name.Contains('/') || name.Contains('\\') || input.ContentType is not ("image/png" or "application/pdf") || string.IsNullOrWhiteSpace(input.ContentBase64) || input.ContentBase64.Length > (EvidenceLimit + 2) / 3 * 4) throw PeopleFailure.Invalid();
        byte[] content;
        try { content = Convert.FromBase64String(input.ContentBase64); } catch (FormatException) { throw PeopleFailure.Invalid(); }
        if (content.Length is < 1 or > EvidenceLimit) throw PeopleFailure.Invalid();
        if (input.ContentType == "image/png") content = PngPhoto.Normalize(content) ?? throw PeopleFailure.Invalid();
        else if (content.Length < 12 || !content.AsSpan(0, 5).SequenceEqual("%PDF-"u8) || !Encoding.ASCII.GetString(content.AsSpan(Math.Max(0, content.Length - 1024))).Contains("%%EOF", StringComparison.Ordinal)) throw PeopleFailure.Invalid();
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var person = await EmployeeAsync(c, tx, employee, ct) ?? throw PeopleFailure.Missing();
        if (person.UserId != me.Id || person.Status != "Active") throw PeopleFailure.Conflict("Active employment is required to upload evidence.");
        var id = Guid.NewGuid();
        await c.ExecuteAsync(Cmd("INSERT [leave].EvidenceFiles(Id,OrganizationId,OwnerEmployeeId,CreatedByUserId,FileName,ContentType,SizeBytes,ContentHash,Content) VALUES(@Id,@Org,@Employee,@User,@Name,@Type,@Size,@Hash,@Content);", new { Id = id, Org, Employee = employee, User = me.Id, Name = name, Type = input.ContentType, Size = content.Length, Hash = SHA256.HashData(content), Content = content }, tx, ct));
        await tx.CommitAsync(ct); return new(id, name, input.ContentType, content.Length);
    }
    public async Task<(byte[] Content, string ContentType)> EvidenceAsync(MeResponse me, Guid id, CancellationToken ct)
    {
        await using var c = await connections.OpenAsync(ct); await using var tx = await c.BeginTransactionAsync(ct); await GateAsync(c, tx, ct);
        var file = await c.QuerySingleOrDefaultAsync<EvidenceRow>(Cmd("SELECT OwnerEmployeeId,ContentType,Content FROM [leave].EvidenceFiles WHERE OrganizationId=@Org AND Id=@Id;", new { Org, Id = id }, tx, ct)) ?? throw PeopleFailure.Missing();
        var allowed = me.EmployeeId == file.OwnerEmployeeId && OwnRead(me);
        if (!allowed)
        {
            var used = await c.ExecuteScalarAsync<int>(Cmd("SELECT COUNT(*) FROM [leave].SimpleRequests WHERE OrganizationId=@Org AND AttachmentId=@Id AND EmployeeId=@Employee;", new { Org, Id = id, Employee = file.OwnerEmployeeId }, tx, ct));
            allowed = used > 0 && await PrivateAsync(c, tx, me, file.OwnerEmployeeId, ct);
        }
        if (!allowed) throw PeopleFailure.Missing();
        await tx.CommitAsync(ct); return (file.Content, file.ContentType);
    }
    private sealed class EvidenceRow { public Guid OwnerEmployeeId { get; set; } public string ContentType { get; set; } = ""; public byte[] Content { get; set; } = []; }
}
