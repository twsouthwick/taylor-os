using System.Buffers.Binary;

namespace TayOs.Components.Cards;

internal static class CardImageFormat
{
    private const int MaxDimension = 4096;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static ReadOnlySpan<byte> PngEnd => [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];

    // Check the container and its declared canvas without decoding pixels on the server.
    internal static string? Detect(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 57 && bytes.StartsWith(PngSignature)
            && bytes[8..16].SequenceEqual("\0\0\0\rIHDR"u8)
            && bytes[^12..].SequenceEqual(PngEnd)
            && Dimensions(BinaryPrimitives.ReadInt32BigEndian(bytes[16..]), BinaryPrimitives.ReadInt32BigEndian(bytes[20..]))
            && PngHasData(bytes[33..^12]))
            return "image/png";

        if (bytes.Length >= 14 && (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
            && bytes[^1] == 0x3b
            && Dimensions(BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..])))
            return "image/gif";

        if (bytes.Length >= 22 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)
            && BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) == bytes.Length - 8 && WebPDimensions(bytes))
            return "image/webp";

        return bytes.Length >= 13 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[^2] == 0xff && bytes[^1] == 0xd9
            && JpegDimensions(bytes[2..]) ? "image/jpeg" : null;
    }

    private static bool Dimensions(int width, int height) => width is > 0 and <= MaxDimension && height is > 0 and <= MaxDimension;

    private static bool PngHasData(ReadOnlySpan<byte> chunks)
    {
        var hasData = false;
        while (chunks.Length >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunks);
            if (length > chunks.Length - 12)
                return false;

            hasData |= length > 0 && chunks[4..8].SequenceEqual("IDAT"u8);
            chunks = chunks[((int)length + 12)..];
        }

        return chunks.IsEmpty && hasData;
    }

    private static bool JpegDimensions(ReadOnlySpan<byte> bytes)
    {
        while (bytes.Length >= 4 && bytes[0] == 0xff)
        {
            bytes = bytes[1..];
            if (bytes[0] == 0xff)
                continue;

            var marker = bytes[0];
            if (marker is < 0xc0 or 0xd8 or 0xd9 or 0xda)
                return false;

            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes[1..]);
            if (length < 2 || length >= bytes.Length)
                return false;

            if (marker is 0xc0 or 0xc1 or 0xc2)
                return length >= 8 && Dimensions(BinaryPrimitives.ReadUInt16BigEndian(bytes[6..]), BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]));

            bytes = bytes[(length + 1)..];
        }

        return false;
    }

    private static bool WebPDimensions(ReadOnlySpan<byte> bytes)
    {
        var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes[16..]);
        if ((ulong)chunkSize + (chunkSize & 1) > (ulong)(bytes.Length - 20))
            return false;

        var data = bytes[20..];
        var chunk = bytes[12..16];
        if (chunk.SequenceEqual("VP8 "u8) && chunkSize >= 10 && data[3] == 0x9d && data[4] == 1 && data[5] == 0x2a)
            return Dimensions(BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3fff,
                BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3fff);

        if (chunk.SequenceEqual("VP8L"u8) && chunkSize >= 5 && data[0] == 0x2f)
        {
            var packed = BinaryPrimitives.ReadUInt32LittleEndian(data[1..]);
            return Dimensions((int)(packed & 0x3fff) + 1, (int)((packed >> 14) & 0x3fff) + 1);
        }

        return chunk.SequenceEqual("VP8X"u8) && chunkSize == 10 &&
            Dimensions(1 + (data[4] | (data[5] << 8) | (data[6] << 16)), 1 + (data[7] | (data[8] << 8) | (data[9] << 16)));
    }
}
