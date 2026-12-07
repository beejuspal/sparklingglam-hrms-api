using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using HRMS.Api.Features.EmployeePhotos;

namespace HRMS.IntegrationTests;

public sealed class EmployeePhotoTests
{
    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task HrCanUploadPrivatePngAndStalePhotoMutationCannotOverwriteIt()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var employee = await EmployeeAsync(fixture);
        await GrantAsync(fixture, "employees.update", "employees.read");
        await fixture.LoginAsync();
        var version = await VersionAsync(fixture, employee);
        var png = CreatePhoto();
        using var upload = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}/photo", new { contentType = "image/png", imageBase64 = Convert.ToBase64String(png), version });
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var changed = await upload.Content.ReadFromJsonAsync<PhotoChanged>();
        Assert.NotEqual(version, changed!.Version);
        using var photo = await fixture.Browser.GetAsync($"/api/v1/people/employees/{employee}/photo");
        Assert.Equal(HttpStatusCode.OK, photo.StatusCode);
        Assert.Equal("image/png", photo.Content.Headers.ContentType!.MediaType);
        Assert.True(photo.Headers.CacheControl!.NoStore);
        Assert.Equal("nosniff", Assert.Single(photo.Headers.GetValues("X-Content-Type-Options")));
        Assert.NotEmpty(await photo.Content.ReadAsByteArrayAsync());
        using var stale = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}/photo/remove", new { version });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal(1, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM files.FileObjects WHERE OrganizationId=@Org;"));
        using var remove = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}/photo/remove", new { version = changed.Version });
        Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
        using var missing = await fixture.Browser.GetAsync($"/api/v1/people/employees/{employee}/photo");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(2, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM people.ChangeAuditLogs WHERE OrganizationId=@Org AND EntityId=@Employee;", new { Employee = employee }));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task TeamReadersCannotFetchPrivatePhotosAndEmployeesCannotUploadThem()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var employee = await EmployeeAsync(fixture);
        await GrantAsync(fixture, "employees.read.team", "employees.read.own");
        await fixture.LoginAsync();
        using var read = await fixture.Browser.GetAsync($"/api/v1/people/employees/{employee}/photo");
        using var write = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}/photo", new { contentType = "image/png", imageBase64 = Convert.ToBase64String(CreatePhoto()), version = await VersionAsync(fixture, employee) });
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM files.FileObjects WHERE OrganizationId=@Org;"));
    }

    [SqlServerFact]
    [Trait("Category", "SqlServer")]
    public async Task InvalidContentTypePayloadAndOversizePhotoAreRejectedWithoutFiles()
    {
        await using var fixture = await AuthFixture.CreateAsync();
        var employee = await EmployeeAsync(fixture);
        await GrantAsync(fixture, "employees.update");
        await fixture.LoginAsync();
        var version = await VersionAsync(fixture, employee);
        foreach (var input in new[]
        {
            new { contentType = "image/svg+xml", imageBase64 = Convert.ToBase64String("<svg/>"u8), version },
            new { contentType = "image/png", imageBase64 = "not-base64", version },
            new { contentType = "image/png", imageBase64 = Convert.ToBase64String(new byte[262145]), version }
        })
        {
            using var response = await fixture.Browser.PostAsync($"/api/v1/people/employees/{employee}/photo", input);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Equal(0, await fixture.ScalarAsync<int>("SELECT COUNT(*) FROM files.FileObjects WHERE OrganizationId=@Org;"));
        Assert.Equal(version, await VersionAsync(fixture, employee));
    }

    private static async Task<string> VersionAsync(AuthFixture fixture, Guid employee) => Convert.ToBase64String(await fixture.ScalarAsync<byte[]>("SELECT Version FROM people.Employees WHERE OrganizationId=@Org AND Id=@Employee;", new { Employee = employee }));
    private static async Task<Guid> EmployeeAsync(AuthFixture fixture)
    {
        var id = Guid.NewGuid();
        await fixture.ExecuteAsync("""
            INSERT people.Employees(Id,OrganizationId,EmployeeCode,FirstName,LastName,WorkEmail,JoiningDate,Status)
            VALUES(@Id,@Org,@Code,'Photo','Test',@Email,'2000-01-01','Active');
            """, new { Id = id, Code = id.ToString("N"), Email = $"photo-{id:N}@example.invalid" });
        return id;
    }
    private static async Task GrantAsync(AuthFixture fixture, params string[] permissions)
    {
        foreach (var permission in permissions)
            await fixture.ExecuteAsync("""
                INSERT auth.RolePermissions(OrganizationId,RoleId,PermissionId)
                SELECT @Org,r.Id,p.Id FROM auth.Roles r CROSS JOIN auth.Permissions p
                WHERE r.OrganizationId=@Org AND r.Code='Employee' AND p.Code=@Permission
                  AND NOT EXISTS(SELECT 1 FROM auth.RolePermissions rp WHERE rp.OrganizationId=@Org AND rp.RoleId=r.Id AND rp.PermissionId=p.Id);
                """, new { Permission = permission });
    }
    private static byte[] CreatePhoto()
    {
        using var result = new MemoryStream(); result.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13]; BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), 1); BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), 1); header[8] = 8; header[9] = 6;
        WriteChunk(result, "IHDR", header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write([0, 30, 60, 90, 255]);
        WriteChunk(result, "IDAT", compressed.ToArray()); WriteChunk(result, "IEND", []);
        return result.ToArray();
    }
    private static void WriteChunk(Stream stream, string name, byte[] content)
    {
        var type = System.Text.Encoding.ASCII.GetBytes(name); var crc = uint.MaxValue;
        foreach (var value in type.Concat(content)) { crc ^= value; for (var index = 0; index < 8; index++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320 : 0); }
        Span<byte> number = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(number, content.Length); stream.Write(number); stream.Write(type); stream.Write(content); BinaryPrimitives.WriteUInt32BigEndian(number, ~crc); stream.Write(number);
    }
}
