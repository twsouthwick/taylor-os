using System.Buffers.Binary;

namespace TayOs.Services;

/// <summary>
/// Removes metadata such as EXIF, XMP, IPTC and comments from PNG, JPEG, GIF and WebP images without decoding them. Every
/// length is checked against the bytes that remain before it's used, structures are counted, and anything truncated,
/// overlapping, oversized or unexpected rejects the whole image rather than passing it through.
/// </summary>
internal static class ImageMetadata
{
    internal const int MaxSegments = 4096;

    /// <summary>
    /// A copy of <paramref name="image"/> without its metadata, or null when it isn't a well-formed image of
    /// <paramref name="contentType"/>.
    /// </summary>
    public static byte[]? Strip(ReadOnlySpan<byte> image, string contentType) => contentType switch
    {
        "image/jpeg" => StripJpeg(image),
        "image/png" => StripPng(image),
        "image/gif" => StripGif(image),
        "image/webp" => StripWebP(image),
        _ => null,
    };

    // JPEG: keep the structural segments, APP0 (JFIF), the ICC profile in APP2 and Adobe's APP14 color transform. Drop
    // APP1 (EXIF, XMP), every other APPn (IPTC, MPF previews and vendor data), comments and anything after EOI.
    private static byte[]? StripJpeg(ReadOnlySpan<byte> image)
    {
        if (image is not [0xFF, 0xD8, ..])
            return null;

        var output = new Output(image.Length);
        output.Write(image[..2]);
        var position = 2;
        var segments = 0;
        var scanned = false;
        while (true)
        {
            if (++segments > MaxSegments || position >= image.Length || image[position] != 0xFF)
                return null;
            // Fill bytes may pad a marker.
            while (position < image.Length && image[position] == 0xFF)
                position++;
            if (position >= image.Length)
                return null;

            var marker = image[position++];
            switch (marker)
            {
                case 0xD9:
                    if (!scanned)
                        return null;
                    output.Write([0xFF, 0xD9]);
                    return output.ToArray();
                case 0x00 or 0x01 or (>= 0xD0 and <= 0xD8):
                    return null;
            }

            if (position + 2 > image.Length)
                return null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(image[position..]);
            if (length < 2 || position + length > image.Length)
                return null;
            var segment = image.Slice(position, length);
            var payload = segment[2..];
            position += length;

            if (KeepJpegSegment(marker, payload))
            {
                output.Write([0xFF, marker]);
                output.Write(segment);
            }

            if (marker != 0xDA)
                continue;

            // Entropy-coded data runs to the next marker that isn't stuffing (FF 00) or a restart marker.
            scanned = true;
            var start = position;
            while (true)
            {
                var next = image[position..].IndexOf((byte)0xFF);
                if (next < 0 || position + next + 1 >= image.Length)
                    return null;
                position += next;
                var following = image[position + 1];
                if (following == 0x00 || following is >= 0xD0 and <= 0xD7)
                {
                    position += 2;
                    continue;
                }
                break;
            }
            output.Write(image[start..position]);
        }
    }

    private static bool KeepJpegSegment(byte marker, ReadOnlySpan<byte> payload) => marker switch
    {
        0xE0 => true,
        0xE2 => payload.StartsWith("ICC_PROFILE\0"u8),
        0xEE => payload.StartsWith("Adobe"u8),
        >= 0xE1 and <= 0xEF => false,
        0xFE => false,
        _ => true,
    };

    private static readonly HashSet<string> PngAncillaryChunks = new(StringComparer.Ordinal)
    {
        "tRNS", "cHRM", "gAMA", "iCCP", "sBIT", "sRGB", "cICP", "mDCv", "cLLi", "bKGD", "hIST", "pHYs", "acTL", "fcTL", "fdAT",
    };

    // PNG: keep the critical chunks and the color, transparency, physical size and animation chunks. Drop text, eXIf,
    // tIME and any other ancillary chunk, and anything after IEND. An unknown critical chunk rejects the image.
    private static byte[]? StripPng(ReadOnlySpan<byte> image)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!image.StartsWith(signature))
            return null;

        var output = new Output(image.Length);
        output.Write(signature);
        var position = signature.Length;
        var chunks = 0;
        var sawHeader = false;
        var sawPalette = false;
        var sawData = false;
        var dataEnded = false;
        while (true)
        {
            if (++chunks > MaxSegments || position + 12 > image.Length)
                return null;
            var length = BinaryPrimitives.ReadUInt32BigEndian(image[position..]);
            if (length > (uint)(image.Length - position - 12))
                return null;
            var typeBytes = image.Slice(position + 4, 4);
            foreach (var c in typeBytes)
            {
                if (!char.IsAsciiLetter((char)c))
                    return null;
            }
            var type = System.Text.Encoding.ASCII.GetString(typeBytes);
            var chunk = image.Slice(position, 12 + (int)length);
            position += chunk.Length;

            if (!sawHeader)
            {
                if (type != "IHDR" || length != 13)
                    return null;
                sawHeader = true;
                output.Write(chunk);
                continue;
            }

            switch (type)
            {
                case "IHDR":
                    return null;
                case "IEND":
                    if (!sawData || length != 0)
                        return null;
                    output.Write(chunk);
                    return output.ToArray();
                case "IDAT":
                    // Image data must be one run of consecutive chunks.
                    if (dataEnded)
                        return null;
                    sawData = true;
                    output.Write(chunk);
                    continue;
                case "PLTE":
                    if (sawPalette || sawData)
                        return null;
                    sawPalette = true;
                    output.Write(chunk);
                    break;
                default:
                    // An uppercase first letter marks a critical chunk this stripper doesn't know, which can't be dropped.
                    if (char.IsAsciiLetterUpper(type[0]))
                        return null;
                    if (PngAncillaryChunks.Contains(type))
                        output.Write(chunk);
                    break;
            }
            dataEnded = sawData;
        }
    }

    // GIF: keep image descriptors, graphic control and plain text extensions and the looping application extensions.
    // Drop comments, every other application extension (XMP, vendor data) and anything after the trailer.
    private static byte[]? StripGif(ReadOnlySpan<byte> image)
    {
        if (image.Length < 13 || !(image.StartsWith("GIF87a"u8) || image.StartsWith("GIF89a"u8)))
            return null;

        var output = new Output(image.Length);
        var position = 13;
        var flags = image[10];
        if ((flags & 0x80) != 0)
            position += 3 * (1 << ((flags & 0x07) + 1));
        if (position > image.Length)
            return null;
        output.Write(image[..position]);

        var blocks = 0;
        var sawImage = false;
        while (true)
        {
            if (++blocks > MaxSegments || position >= image.Length)
                return null;
            var start = position;
            switch (image[position++])
            {
                case 0x3B:
                    if (!sawImage)
                        return null;
                    output.Write([0x3B]);
                    return output.ToArray();
                case 0x2C:
                {
                    if (position + 9 > image.Length)
                        return null;
                    var local = image[position + 8];
                    position += 9;
                    if ((local & 0x80) != 0)
                        position += 3 * (1 << ((local & 0x07) + 1));
                    // The LZW minimum code size precedes the data sub-blocks.
                    if (++position > image.Length || SkipSubBlocks(image, ref position) is not true)
                        return null;
                    sawImage = true;
                    output.Write(image[start..position]);
                    break;
                }
                case 0x21:
                {
                    if (position >= image.Length)
                        return null;
                    var label = image[position++];
                    var body = position;
                    if (SkipSubBlocks(image, ref position) is not true)
                        return null;
                    if (KeepGifExtension(label, image[body..position]))
                        output.Write(image[start..position]);
                    break;
                }
                default:
                    return null;
            }
        }
    }

    private static bool KeepGifExtension(byte label, ReadOnlySpan<byte> subBlocks) => label switch
    {
        0xF9 or 0x01 => true,
        0xFF => subBlocks is [11, ..] && (subBlocks[1..12].SequenceEqual("NETSCAPE2.0"u8) || subBlocks[1..12].SequenceEqual("ANIMEXTS1.0"u8)),
        _ => false,
    };

    // Each sub-block is a size byte and that many bytes; a zero size ends the sequence.
    private static bool? SkipSubBlocks(ReadOnlySpan<byte> image, ref int position)
    {
        for (var count = 0; count <= image.Length; count++)
        {
            if (position >= image.Length)
                return null;
            var size = image[position++];
            if (size == 0)
                return true;
            if (position + size > image.Length)
                return null;
            position += size;
        }
        return null;
    }

    private static readonly HashSet<string> WebPChunks = new(StringComparer.Ordinal)
    {
        "VP8 ", "VP8L", "VP8X", "ALPH", "ANIM", "ANMF", "ICCP",
    };

    // WebP: keep the image, alpha, animation and ICC chunks. Drop EXIF, XMP and unknown chunks, clear VP8X's EXIF and
    // XMP flags and rewrite the RIFF size.
    private static byte[]? StripWebP(ReadOnlySpan<byte> image)
    {
        if (image.Length < 12 || !image.StartsWith("RIFF"u8) || !image.Slice(8, 4).SequenceEqual("WEBP"u8))
            return null;
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(image[4..]);
        if (riffSize < 4 || riffSize > (uint)(image.Length - 8) || (riffSize & 1) != 0)
            return null;
        var end = 8 + (int)riffSize;

        var output = new Output(image.Length);
        output.Write(image[..12]);
        var position = 12;
        var chunks = 0;
        var sawImage = false;
        var stillImages = 0;
        var alphas = 0;
        while (position < end)
        {
            if (++chunks > MaxSegments || position + 8 > end)
                return null;
            var type = System.Text.Encoding.ASCII.GetString(image.Slice(position, 4));
            var size = BinaryPrimitives.ReadUInt32LittleEndian(image[(position + 4)..]);
            var padded = (long)size + (size & 1);
            if (padded > end - position - 8)
                return null;
            var chunk = image.Slice(position, 8 + (int)padded);
            position += chunk.Length;

            if (type == "VP8X")
            {
                if (chunks != 1 || size != 10)
                    return null;
                var header = chunk.ToArray();
                // Bits 3 and 2 of the flags byte announce EXIF and XMP chunks.
                header[8] &= unchecked((byte)~0x0C);
                output.Write(header);
                continue;
            }
            // A second still image or alpha chunk is ambiguous, so it rejects the image.
            if ((type is "VP8 " or "VP8L" && ++stillImages > 1) || (type == "ALPH" && ++alphas > 1))
                return null;
            if (type is "VP8 " or "VP8L" or "ANMF")
                sawImage = true;
            if (WebPChunks.Contains(type))
                output.Write(chunk);
        }

        if (!sawImage)
            return null;
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), (uint)(result.Length - 8));
        return result;
    }

    // Never grows past the input, since the stripped image is a subset of it.
    private sealed class Output(int capacity)
    {
        private readonly byte[] _buffer = new byte[capacity];
        private int _length;

        public void Write(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(_buffer.AsSpan(_length));
            _length += bytes.Length;
        }

        public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();
    }
}
