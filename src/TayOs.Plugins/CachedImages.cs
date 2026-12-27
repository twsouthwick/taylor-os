using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Plugins;

/// <summary>Validated image bytes a provider cached, with the media type it sniffed from their signature.</summary>
public sealed record CachedImage(ReadOnlyMemory<byte> Bytes, string ContentType);

/// <summary>
/// A provider's cache of validated images. The dashboard serves each one to signed-in owners from
/// <c><see cref="RoutePrefix"/>/{key}</c> on its own origin. Reads never fetch.
/// </summary>
public interface ICachedImageReader
{
    /// <summary>The provider's own path prefix, such as <c>/traffic/cameras/images</c>: lowercase segments, no trailing slash.</summary>
    string RoutePrefix { get; }

    /// <summary>The cached image for the unguessable <paramref name="key"/>, or null when it's unknown or expired.</summary>
    CachedImage? Read(Guid key);
}

public static partial class CachedImageReaderExtensions
{
    /// <summary>Whether <paramref name="prefix"/> is a valid <see cref="ICachedImageReader.RoutePrefix"/>.</summary>
    public static bool IsValidRoutePrefix(string? prefix) => prefix is { Length: <= 128 } && RoutePrefixPattern().IsMatch(prefix);

    [GeneratedRegex("^(/[a-z0-9][a-z0-9-]*)+$", RegexOptions.CultureInvariant)]
    private static partial Regex RoutePrefixPattern();

    extension(ITayOsBuilder builder)
    {
        /// <summary>Registers a singleton <see cref="ICachedImageReader"/> whose images the dashboard serves under its prefix.</summary>
        public ITayOsBuilder AddCachedImageReader<TReader>()
            where TReader : class, ICachedImageReader
        {
            builder.Builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<ICachedImageReader, TReader>());
            return builder;
        }
    }
}
