using System.Buffers.Binary;
using System.IO.Compression;

namespace HRMS.Infrastructure.EmployeePhotos;

/// <summary>
/// Accepts a deliberately small static PNG subset, validates the complete bounded scanline stream,
/// and writes only image chunks. Metadata, animation and trailing payloads never reach storage.
/// </summary>
public static class PngPhoto
{
    public const int MaxBytes = 256 * 1024;
    public const int MaxDimension = 2048;
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    public static byte[]? Normalize(byte[] bytes)
    {
        if (bytes.Length is < 57 or > MaxBytes || !bytes.AsSpan(0, 8).SequenceEqual(Signature)) return null;
        try
        {
            var offset = 8;
            byte[]? header = null;
            var sawData = false;
            var endedData = false;
            var sawEnd = false;
            using var compressed = new MemoryStream();
            while (offset <= bytes.Length - 12)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4));
                if (length > bytes.Length - offset - 12) return null;
                var size = (int)length;
                var type = bytes.AsSpan(offset + 4, 4);
                var data = bytes.AsSpan(offset + 8, size);
                var crc = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 8 + size, 4));
                if (Crc(bytes.AsSpan(offset + 4, size + 4)) != crc) return null;
                foreach (var letter in type)
                    if (letter is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z')) return null;
                if ((type[2] & 32) != 0) return null;
                if (header is null && !type.SequenceEqual("IHDR"u8)) return null;
                if (type.SequenceEqual("IHDR"u8))
                {
                    if (header is not null || size != 13) return null;
                    header = data.ToArray();
                }
                else if (type.SequenceEqual("IDAT"u8))
                {
                    if (endedData) return null;
                    sawData = true;
                    compressed.Write(data);
                }
                else if (type.SequenceEqual("IEND"u8))
                {
                    if (size != 0 || !sawData || offset + 12 != bytes.Length) return null;
                    sawEnd = true;
                    break;
                }
                else
                {
                    if (sawData) endedData = true;
                    if (type.SequenceEqual("acTL"u8) || type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8)) return null;
                    // A suggested palette is not needed for the non-indexed subset accepted below.
                    if (type.SequenceEqual("PLTE"u8))
                    {
                        if (sawData || size is < 3 or > 768 || size % 3 != 0) return null;
                    }
                    else if ((type[0] & 32) == 0) return null;
                }
                offset += size + 12;
            }
            if (header is null || !sawEnd) return null;
            var width = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0, 4));
            var height = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4, 4));
            if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension || header[8] != 8 ||
                header[10] != 0 || header[11] != 0 || header[12] != 0) return null;
            var channels = header[9] switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
            if (channels == 0) return null;
            var row = new byte[checked((int)width * channels + 1)];
            compressed.Position = 0;
            using var normalizedData = new MemoryStream();
            using (var decoder = new ZLibStream(compressed, CompressionMode.Decompress, leaveOpen: true))
            using (var encoder = new ZLibStream(normalizedData, CompressionLevel.Optimal, leaveOpen: true))
            {
                for (var y = 0; y < height; y++)
                {
                    decoder.ReadExactly(row);
                    if (row[0] > 4) return null;
                    encoder.Write(row);
                }
                if (decoder.ReadByte() != -1) return null;
            }
            using var result = new MemoryStream();
            result.Write(Signature);
            WriteChunk(result, "IHDR"u8, header);
            WriteChunk(result, "IDAT"u8, normalizedData.ToArray());
            WriteChunk(result, "IEND"u8, []);
            return result.Length <= MaxBytes ? result.ToArray() : null;
        }
        catch (IOException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        stream.Write(number);
        stream.Write(type);
        stream.Write(data);
        var crcData = new byte[4 + data.Length];
        type.CopyTo(crcData);
        data.CopyTo(crcData.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc(crcData));
        stream.Write(number);
    }

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
        }
        return crc ^ uint.MaxValue;
    }
}
