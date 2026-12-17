using System.Security.Cryptography;
using System.Text.Json;

namespace TayOs.Services.News;

internal sealed record FeedMetadata(string Title, string? SiteUrl);
internal sealed record FeedItem(string Key, string Title, string? Url, string? Excerpt, DateTimeOffset? PublishedAtUtc)
{
    internal string ContentHash() => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this)));
}
