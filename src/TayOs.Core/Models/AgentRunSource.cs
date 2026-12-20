using TayOs.Services;

namespace TayOs.Models;

/// <summary>Attribution supplied by a host-bound tool, never by the model.</summary>
public sealed record AgentRunSource(string Label, string? Url = null)
{
    public Uri? SafeLink() =>
        Url is { Length: <= 2048 } value && !value.Any(char.IsControl)
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && PublicDestinationPolicy.TryNormalize(uri, requireHttps: false, out var normalized)
            ? normalized
            : null;
}
