using System.Buffers.Binary;
using System.Text;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class ImageMetadataTests
{
    private static readonly byte[] Entropy = [0x12, 0xFF, 0x00, 0x34, 0xFF, 0xD0, 0x56];

    [Fact]
    public void JpegLosesExifXmpAndCommentsButKeepsItsImageData()
    {
        // Arrange
        var image = Jpeg(Segment(0xE0, "JFIF\0\u0001\u0002\0\0\u0001\0\u0001\0\0"), Segment(0xE1, "Exif\0\0GPS 47.6N"),
            Segment(0xE1, "http://ns.adobe.com/xap/1.0/\0<x:xmpmeta>Private</x:xmpmeta>"), Segment(0xED, "Photoshop 3.0\0IPTC"),
            Segment(0xFE, "Taken at home"), Segment(0xE2, "ICC_PROFILE\0\u0001\u0001"), Segment(0xC0, "\u0008"),
            Segment(0xDA, "\u0001"));

        // Act
        var stripped = ImageMetadata.Strip(image, "image/jpeg");

        // Assert
        Assert.NotNull(stripped);
        var text = Encoding.Latin1.GetString(stripped);
        Assert.DoesNotContain("Exif", text);
        Assert.DoesNotContain("xmpmeta", text);
        Assert.DoesNotContain("IPTC", text);
        Assert.DoesNotContain("Taken at home", text);
        Assert.Contains("JFIF", text);
        Assert.Contains("ICC_PROFILE", text);
        Assert.True(stripped.AsSpan().IndexOf(Entropy) > 0);
        Assert.Equal([0xFF, 0xD9], stripped[^2..]);
        Assert.Equal("image/jpeg", ImageSignature.Sniff(stripped));
    }

    public static TheoryData<string, byte[]> MalformedJpegs()
    {
        var valid = Jpeg(Segment(0xE1, "Exif\0\0data"), Segment(0xC0, "\u0008"), Segment(0xDA, "\u0001"));
        var oversized = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(oversized.AsSpan(4), 0xFFFF);
        var tooShort = (byte[])valid.Clone();
        BinaryPrimitives.WriteUInt16BigEndian(tooShort.AsSpan(4), 1);
        return new()
        {
            { "truncated", valid[..^5] },
            { "oversized length", oversized },
            { "length shorter than itself", tooShort },
            { "missing end marker", valid[..^2] },
            { "end marker before any scan", [0xFF, 0xD8, 0xFF, 0xD9] },
            { "nested start marker", Jpeg(Segment(0xC0, "\u0008"), [0xFF, 0xD8], Segment(0xDA, "\u0001")) },
            { "garbage between segments", Jpeg(Segment(0xC0, "\u0008"), [0x00], Segment(0xDA, "\u0001")) },
            { "only the signature", [0xFF, 0xD8] },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedJpegs))]
    public void MalformedJpegsAreRejected(string reason, byte[] image)
    {
        // Arrange
        Assert.NotNull(reason);

        // Act
        var stripped = ImageMetadata.Strip(image, "image/jpeg");

        // Assert
        Assert.Null(stripped);
    }

    [Fact]
    public void PngLosesTextExifAndTimeButKeepsItsImageAndColorChunks()
    {
        // Arrange
        var image = Png(Chunk("IHDR", new byte[13]), Chunk("tEXt", "Author\0Taylor"), Chunk("eXIf", "MM\0*GPS"),
            Chunk("iTXt", "XML:com.adobe.xmp\0\0\0\0\0<x:xmpmeta/>"), Chunk("tIME", "\u0007\u00ea\u0001\u0001\0\0\0"),
            Chunk("gAMA", "\0\0\0\u0001"), Chunk("PLTE", "\0\0\0"), Chunk("IDAT", "pixels"), Chunk("IDAT", "more"),
            Chunk("IEND", ""));

        // Act
        var stripped = ImageMetadata.Strip(image, "image/png");

        // Assert
        Assert.NotNull(stripped);
        var text = Encoding.Latin1.GetString(stripped);
        Assert.DoesNotContain("Taylor", text);
        Assert.DoesNotContain("eXIf", text);
        Assert.DoesNotContain("xmpmeta", text);
        Assert.DoesNotContain("tIME", text);
        Assert.Contains("gAMA", text);
        Assert.Contains("pixels", text);
        Assert.Contains("more", text);
        Assert.Equal("image/png", ImageSignature.Sniff(stripped));
    }

    public static TheoryData<string, byte[]> MalformedPngs()
    {
        var header = Chunk("IHDR", new byte[13]);
        var data = Chunk("IDAT", "pixels");
        var end = Chunk("IEND", "");
        var valid = Png(header, data, end);
        var oversized = Png(header, data, end);
        BinaryPrimitives.WriteUInt32BigEndian(oversized.AsSpan(8 + 25), 0x7FFFFFFF);
        return new()
        {
            { "truncated", valid[..^4] },
            { "oversized length", oversized },
            { "missing end chunk", Png(header, data) },
            { "first chunk is not the header", Png(data, header, end) },
            { "duplicate header", Png(header, header, data, end) },
            { "duplicate palette", Png(header, Chunk("PLTE", "\0\0\0"), Chunk("PLTE", "\0\0\0"), data, end) },
            { "palette after data", Png(header, data, Chunk("PLTE", "\0\0\0"), end) },
            { "data split by another chunk", Png(header, data, Chunk("tEXt", "a\0b"), data, end) },
            { "unknown critical chunk", Png(header, Chunk("ABCD", "x"), data, end) },
            { "no image data", Png(header, end) },
            { "non-letter chunk type", Png(header, Chunk("ID\0T", "x"), data, end) },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedPngs))]
    public void MalformedPngsAreRejected(string reason, byte[] image)
    {
        // Arrange
        Assert.NotNull(reason);

        // Act
        var stripped = ImageMetadata.Strip(image, "image/png");

        // Assert
        Assert.Null(stripped);
    }

    [Fact]
    public void GifLosesCommentsAndXmpButKeepsFramesAndLooping()
    {
        // Arrange
        var image = Gif(Extension(0xFE, "Taken at home"), Extension(0xFF, "XMP DataXMP", "<x:xmpmeta/>"),
            Extension(0xFF, "NETSCAPE2.0", "\u0001\0\0"), Extension(0xF9, "\0\0\0\0"), Frame());

        // Act
        var stripped = ImageMetadata.Strip(image, "image/gif");

        // Assert
        Assert.NotNull(stripped);
        var text = Encoding.Latin1.GetString(stripped);
        Assert.DoesNotContain("Taken at home", text);
        Assert.DoesNotContain("xmpmeta", text);
        Assert.Contains("NETSCAPE2.0", text);
        Assert.Equal(0x3B, stripped[^1]);
        Assert.Equal("image/gif", ImageSignature.Sniff(stripped));
    }

    public static TheoryData<string, byte[]> MalformedGifs()
    {
        var valid = Gif(Frame());
        var oversized = Gif([0x21, 0xFE, 0xFF, 0x41, 0x00], Frame());
        return new()
        {
            { "truncated", valid[..^4] },
            { "oversized sub-block", oversized },
            { "missing trailer", valid[..^1] },
            { "no image", Gif() },
            { "unknown block", Gif([0x99], Frame()) },
            { "color table past the end", [.. "GIF89a"u8, 1, 0, 1, 0, 0x87, 0, 0, 0x3B] },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedGifs))]
    public void MalformedGifsAreRejected(string reason, byte[] image)
    {
        // Arrange
        Assert.NotNull(reason);

        // Act
        var stripped = ImageMetadata.Strip(image, "image/gif");

        // Assert
        Assert.Null(stripped);
    }

    [Fact]
    public void WebPLosesExifAndXmpClearsTheirFlagsAndRewritesItsSize()
    {
        // Arrange
        var image = WebP(Chunk4("VP8X", [0x0C | 0x10, 0, 0, 0, 0, 0, 0, 0, 0, 0]), Chunk4("ALPH", "a"u8.ToArray()),
            Chunk4("VP8 ", "frame"u8.ToArray()), Chunk4("EXIF", "GPS 47.6N"u8.ToArray()), Chunk4("XMP ", "<x:xmpmeta/>"u8.ToArray()));

        // Act
        var stripped = ImageMetadata.Strip(image, "image/webp");

        // Assert
        Assert.NotNull(stripped);
        var text = Encoding.Latin1.GetString(stripped);
        Assert.DoesNotContain("GPS", text);
        Assert.DoesNotContain("xmpmeta", text);
        Assert.Contains("frame", text);
        Assert.Equal(0x10, stripped[20]);
        Assert.Equal((uint)(stripped.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(stripped.AsSpan(4)));
        Assert.Equal("image/webp", ImageSignature.Sniff(stripped));
    }

    public static TheoryData<string, byte[]> MalformedWebPs()
    {
        var header = Chunk4("VP8X", new byte[10]);
        var frame = Chunk4("VP8 ", "frame"u8.ToArray());
        var valid = WebP(header, frame);
        var oversized = WebP(header, frame);
        BinaryPrimitives.WriteUInt32LittleEndian(oversized.AsSpan(12 + 18 + 4), 0x7FFFFFFF);
        var riffTooLarge = WebP(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(riffTooLarge.AsSpan(4), 0x7FFFFFFF);
        var oddRiff = WebP(frame);
        BinaryPrimitives.WriteUInt32LittleEndian(oddRiff.AsSpan(4), 5);
        return new()
        {
            { "truncated", valid[..^3] },
            { "oversized chunk", oversized },
            { "riff size past the end", riffTooLarge },
            { "odd riff size", oddRiff },
            { "duplicate extended header", WebP(header, header, frame) },
            { "extended header not first", WebP(frame, header) },
            { "duplicate still image", WebP(frame, frame) },
            { "duplicate alpha", WebP(header, Chunk4("ALPH", [1]), Chunk4("ALPH", [1]), frame) },
            { "metadata only", WebP(header, Chunk4("EXIF", [1, 2])) },
        };
    }

    [Theory]
    [MemberData(nameof(MalformedWebPs))]
    public void MalformedWebPsAreRejected(string reason, byte[] image)
    {
        // Arrange
        Assert.NotNull(reason);

        // Act
        var stripped = ImageMetadata.Strip(image, "image/webp");

        // Assert
        Assert.Null(stripped);
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("image/bmp")]
    [InlineData("text/html")]
    public void OtherFormatsAreRejected(string contentType)
    {
        // Arrange
        var image = "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray();

        // Act
        var stripped = ImageMetadata.Strip(image, contentType);

        // Assert
        Assert.Null(stripped);
    }

    [Fact]
    public void ManySmallSegmentsStopAtTheSegmentLimit()
    {
        // Arrange
        var comments = Enumerable.Range(0, ImageMetadata.MaxSegments + 1).Select(_ => Segment(0xFE, "")).ToArray();
        var image = Jpeg([.. comments, Segment(0xC0, "\u0008"), Segment(0xDA, "\u0001")]);

        // Act
        var stripped = ImageMetadata.Strip(image, "image/jpeg");

        // Assert
        Assert.Null(stripped);
    }

    private static byte[] Jpeg(params byte[][] segments) =>
        [0xFF, 0xD8, .. segments.SelectMany(segment => segment), .. Entropy, 0xFF, 0xD9];

    private static byte[] Segment(byte marker, string payload)
    {
        var bytes = Encoding.Latin1.GetBytes(payload);
        var segment = new byte[4 + bytes.Length];
        segment[0] = 0xFF;
        segment[1] = marker;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(bytes.Length + 2));
        bytes.CopyTo(segment, 4);
        return segment;
    }

    private static byte[] Png(params byte[][] chunks) =>
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. chunks.SelectMany(chunk => chunk)];

    private static byte[] Chunk(string type, string data) => Chunk(type, Encoding.Latin1.GetBytes(data));

    private static byte[] Chunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        return chunk;
    }

    private static byte[] Gif(params byte[][] blocks) =>
        [.. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 0xFF, 0xFF, 0xFF, .. blocks.SelectMany(block => block), 0x3B];

    private static byte[] Frame() => [0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0x02, 0x02, 0x44, 0x01, 0x00];

    private static byte[] Extension(byte label, params string[] subBlocks) =>
        [0x21, label, .. subBlocks.SelectMany(block => (byte[])[(byte)block.Length, .. Encoding.Latin1.GetBytes(block)]), 0x00];

    private static byte[] WebP(params byte[][] chunks)
    {
        byte[] body = [.. "WEBP"u8, .. chunks.SelectMany(chunk => chunk)];
        var image = new byte[8 + body.Length];
        "RIFF"u8.CopyTo(image);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(4), (uint)body.Length);
        body.CopyTo(image, 8);
        return image;
    }

    private static byte[] Chunk4(string type, byte[] data)
    {
        var padded = data.Length + (data.Length & 1);
        var chunk = new byte[8 + padded];
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(4), (uint)data.Length);
        data.CopyTo(chunk, 8);
        return chunk;
    }
}
