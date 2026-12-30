using TayOs.Services;

namespace TayOs.Models;

/// <summary>Attribution supplied by a trusted application source, never by the model.</summary>
public sealed record SourceAttribution(string Label, string? Url = null)
{
    public Uri? SafeLink()
    {
        if (Url is not { Length: <= 2048 } value || value.Any(char.IsControl)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !PublicDestinationPolicy.TryNormalize(uri, requireHttps: false, out var normalized))
        {
            return null;
        }

        // Some providers use a fragment to identify the original record, not just the application.
        var link = new UriBuilder(normalized) { Fragment = uri.Fragment }.Uri;
        return link.AbsoluteUri.Length <= 2048 ? link : null;
    }
}
