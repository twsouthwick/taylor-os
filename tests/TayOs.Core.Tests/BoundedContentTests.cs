using TayOs.Services;
using Xunit;

namespace TayOs.Core.Tests;

[Trait("Category", "Unit")]
public sealed class BoundedContentTests
{
    [Fact]
    public async Task MultiChunkPayloadAtTheLimitRemainsIntactAfterAnotherRead()
    {
        var bytes = new byte[160 * 1024];
        Array.Fill(bytes, (byte)0x42);
        bytes[^1] = 0x21;
        using var content = new StreamContent(new MemoryStream(bytes));
        using var otherContent = new ByteArrayContent(new byte[bytes.Length]);

        var payload = await BoundedContent.ReadAsync(content, bytes.Length, default);
        var otherPayload = await BoundedContent.ReadAsync(otherContent, bytes.Length, default);

        Assert.NotNull(otherPayload);
        Assert.NotSame(payload, otherPayload);
        Assert.Equal(bytes, payload);
    }
}
