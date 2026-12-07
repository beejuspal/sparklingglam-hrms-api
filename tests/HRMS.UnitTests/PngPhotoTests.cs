using System.Buffers.Binary;
using System.IO.Compression;
using HRMS.Infrastructure.EmployeePhotos;

namespace HRMS.UnitTests;

public sealed class PngPhotoTests
{
    [Fact]
    public void ValidStaticPhotoIsCanonicalizedAndMetadataIsRemoved()
    {
        var original = CreatePng(1, 1, [0, 30, 60, 90, 255], includeText: true);
        var normalized = PngPhoto.Normalize(original);
        Assert.NotNull(normalized);
        Assert.True(normalized.Length < original.Length);
        Assert.DoesNotContain("private-metadata", System.Text.Encoding.ASCII.GetString(normalized));
        Assert.Equal(normalized, PngPhoto.Normalize(normalized));
    }

    [Fact]
    public void InvalidCrcTrailingPayloadOversizeDimensionsAndBytesAreRejected()
    {
        var valid = CreatePng(1, 1, [0, 1, 2, 3, 255]);
        var corrupted = valid.ToArray(); corrupted[29] ^= 1;
        Assert.Null(PngPhoto.Normalize(corrupted));
        Assert.Null(PngPhoto.Normalize([.. valid, 0]));
        Assert.Null(PngPhoto.Normalize(new byte[PngPhoto.MaxBytes + 1]));
        Assert.Null(PngPhoto.Normalize(CreatePng(2049, 1, [0])));
        Assert.Null(PngPhoto.Normalize("<svg onload='alert(1)'/>"u8.ToArray()));
    }

    [Fact]
    public void TruncatedExcessScanlinesAndInvalidFilterAreRejected()
    {
        Assert.Null(PngPhoto.Normalize(CreatePng(2, 2, [0, 1, 2, 3])));
        Assert.Null(PngPhoto.Normalize(CreatePng(1, 1, [0, 1, 2, 3, 255, 99])));
        Assert.Null(PngPhoto.Normalize(CreatePng(1, 1, [5, 1, 2, 3, 255])));
    }

    // Generates a small actual RGBA PNG rather than a signature-only test double.
    private static byte[] CreatePng(int width, int height, byte[] scanlines, bool includeText = false)
    {
        using var result = new MemoryStream();
        result.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
        header[8] = 8; header[9] = 6;
        Chunk(result, "IHDR", header);
        if (includeText) Chunk(result, "tEXt", "Comment\0private-metadata"u8.ToArray());
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(scanlines);
        Chunk(result, "IDAT", compressed.ToArray());
        Chunk(result, "IEND", []);
        return result.ToArray();
    }

    private static void Chunk(Stream destination, string name, byte[] content)
    {
        var type = System.Text.Encoding.ASCII.GetBytes(name);
        var crc = uint.MaxValue;
        foreach (var value in type.Concat(content))
        {
            crc ^= value;
            for (var index = 0; index < 8; index++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320 : 0);
        }
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, content.Length); destination.Write(number);
        destination.Write(type); destination.Write(content);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc); destination.Write(number);
    }
}
