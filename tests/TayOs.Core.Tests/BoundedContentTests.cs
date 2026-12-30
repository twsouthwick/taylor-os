using System.Runtime.InteropServices;
using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class BoundedContentTests
{
    [Fact]
    public async Task DeclaredPayloadIsReadDirectlyIntoTheReturnedArray()
    {
        // Arrange
        var bytes = new byte[160 * 1024];
        Array.Fill(bytes, (byte)0x42);
        bytes[^1] = 0x21;
        var stream = new RecordingStream(bytes);
        using var content = new StreamContent(stream);
        content.Headers.ContentLength = bytes.Length;

        // Act
        var payload = await BoundedContent.ReadAsync(content, bytes.Length, default);

        // Assert
        Assert.Equal(bytes, payload);
        Assert.Same(payload, stream.FirstReadBuffer);
    }

    [Theory]
    [InlineData(128 * 1024, 128 * 1024)]
    [InlineData(160 * 1024, 160 * 1024)]
    [InlineData(160 * 1024, 192 * 1024)]
    public async Task UndeclaredPayloadRemainsIntactAfterAnotherRead(int size, int maxBytes)
    {
        // Arrange
        var bytes = new byte[size];
        Array.Fill(bytes, (byte)0x42);
        bytes[^1] = 0x21;
        using var content = new StreamContent(new MemoryStream(bytes));
        content.Headers.ContentLength = null;
        using var otherContent = new StreamContent(new MemoryStream(new byte[size]));
        otherContent.Headers.ContentLength = null;

        var payload = await BoundedContent.ReadAsync(content, maxBytes, default);

        // Act
        var otherPayload = await BoundedContent.ReadAsync(otherContent, maxBytes, default);

        // Assert
        Assert.NotNull(otherPayload);
        Assert.NotSame(payload, otherPayload);
        Assert.Equal(bytes, payload);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public async Task DeclaredLengthMismatchWithinTheLimitFails(int declared)
    {
        // Arrange
        using var content = new ByteArrayContent(new byte[5]);
        content.Headers.ContentLength = declared;

        // Act & Assert
        await Assert.ThrowsAnyAsync<IOException>(() => BoundedContent.ReadAsync(content, 8, default));
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData(2, 5)]
    [InlineData(4, 5)]
    [InlineData(10, 0)]
    public async Task OversizedPayloadReturnsNullAsSoonAsTheLimitIsKnown(int? declared, int bytesRead)
    {
        // Arrange
        var stream = new RecordingStream(new byte[10]);
        using var content = new StreamContent(stream);
        content.Headers.ContentLength = declared;

        // Act
        var payload = await BoundedContent.ReadAsync(content, 4, default);

        // Assert
        Assert.Null(payload);
        Assert.Equal(bytesRead, stream.BytesRead);
    }

    private sealed class RecordingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public byte[]? FirstReadBuffer { get; private set; }
        public int BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FirstReadBuffer is null && MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var segment))
            {
                FirstReadBuffer = segment.Array;
            }

            var read = Read(buffer.Span[..Math.Min(buffer.Length, 16 * 1024)]);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
    }
}
