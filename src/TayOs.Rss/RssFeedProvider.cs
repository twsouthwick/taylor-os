using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Services.News;

namespace TayOs.Rss;

internal sealed class RssFeedProvider(FeedSourceKind kind, IUserDbContextFactory contexts) : IFeedProvider
{
    public FeedSourceKind Kind => kind;

    public IReadOnlyCollection<Type> SupportedFeatures =>
        Kind == FeedSourceKind.Opml ? [typeof(IFeedListFeature)] : [typeof(IFeedEntriesFeature)];

    public bool CanRead(FeedBinding binding) =>
        binding.Kind == Kind && (!binding.CredentialRequired || binding.Credential is not null);

    public void BindFeatures(FeedBinding binding, IFeatureCollection features)
    {
        if (!CanRead(binding))
        {
            return;
        }
        if (Kind == FeedSourceKind.Opml)
        {
            features.Set<IFeedListFeature>(new ListFeature(this, binding));
        }
        else
        {
            features.Set<IFeedEntriesFeature>(new EntriesFeature(this, binding));
        }
    }

    private async Task<(FeedResponse Response, bool Unchanged, RssFeedStateUpdate? Update)> ReadAsync(
        FeedBinding binding, CancellationToken ct)
    {
        var previous = await ReadStateAsync(binding, ct);
        var validators = previous is null ? null : new FeedValidators(previous.ValidatorUrl, previous.ETag, previous.LastModified);
        var response = await binding.FetchAsync(validators, ct);
        if (response.Partial)
        {
            throw new FeedInputException(Kind == FeedSourceKind.Opml ? "The OPML response was incomplete." : "The feed response was incomplete.");
        }
        var hash = response.NotModified
            ? previous?.DocumentHash ?? throw new FeedInputException("The server returned an unexpected not-modified response.")
            : HashDocument(response);
        var update = binding.SourceId is { } id
            ? new RssFeedStateUpdate(binding.OwnerId, id, Kind, binding.CredentialRevision, response.Validators, hash) : null;
        return (response, response.NotModified || hash == previous?.DocumentHash, update);
    }

    private async Task<RssFeedState?> ReadStateAsync(FeedBinding binding, CancellationToken ct)
    {
        if (binding.SourceId is not { } id)
        {
            return null;
        }

        await using var db = await contexts.CreateDbContextAsync(ct);
        if (db.CurrentOwnerId != binding.OwnerId)
        {
            throw new InvalidOperationException("RSS state reads require the source owner's context.");
        }
        return await RssFeedStateUpdate.ForSource(db, id, Kind).AsNoTracking()
            .SingleOrDefaultAsync(row => row.CredentialRevision == binding.CredentialRevision, ct);
    }

    private string HashDocument(FeedResponse response)
    {
        if (Kind == FeedSourceKind.Opml)
        {
            return Convert.ToHexString(SHA256.HashData(response.Body));
        }

        // The effective URL and charset affect the parsed entries even when the bytes are unchanged.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { response.FinalUrl, response.Charset }));
        hash.AppendData(response.Body);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class EntriesFeature(RssFeedProvider provider, FeedBinding binding) : IFeedEntriesFeature
    {
        public async Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(CancellationToken ct)
        {
            var (response, unchanged, update) = await provider.ReadAsync(binding, ct);
            if (unchanged)
            {
                return new(response.CanonicalUrl, null, null, update, response.FromInternalFeed);
            }

            var (metadata, entries) = FeedXml.ReadDocument(response.Body, response.FinalUrl, response.Charset, binding.Credential);
            return new(response.CanonicalUrl, entries, metadata, update, response.FromInternalFeed);
        }
    }

    private sealed class ListFeature(RssFeedProvider provider, FeedBinding binding) : IFeedListFeature
    {
        public async Task<FeedRead<OpmlEntry, string>> ReadAsync(CancellationToken ct)
        {
            var (response, unchanged, update) = await provider.ReadAsync(binding, ct);
            if (unchanged)
            {
                return new(response.CanonicalUrl, null, null, update, response.FromInternalFeed);
            }

            var (title, entries) = FeedXml.ReadOpmlDocument(response.Body, response.Charset);
            return new(response.CanonicalUrl, entries, title, update, response.FromInternalFeed);
        }
    }
}

public static class RssRegistration
{
    public static IServiceCollection AddTayOsRss(this IServiceCollection services)
    {
        Register(FeedSourceKind.Feed);
        Register(FeedSourceKind.Opml);
        return services.AddDbModelPlugin<RssFeedStateModel>();

        void Register(FeedSourceKind kind) => services.TryAddKeyedScoped<IFeedProvider>(kind.Id,
            (sp, _) => new RssFeedProvider(kind, sp.GetRequiredService<IUserDbContextFactory>()));
    }
}
