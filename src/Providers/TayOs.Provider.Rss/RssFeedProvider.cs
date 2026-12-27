using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using TayOs.Feeds;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Provider.Rss;

/// <summary>Binds the RSS and Atom entries feature to feeds, and the list feature to OPML lists, that it can read.</summary>
internal sealed class RssFeedProvider : IFeatureProvider<IFeedFeatureContext>
{
    internal static IntegrationProvider Registration { get; } = new("rss", "RSS and OPML")
    {
        Description = "Follow RSS and Atom feeds and OPML lists.",
        Capabilities = [typeof(IFeedEntriesFeature), typeof(IFeedListFeature)],
        SetupCapabilities = [typeof(IFeedEntriesFeature)]
    };

    public ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var kind = context.Host.Kind;
        if ((kind != FeedSourceKind.Feed && kind != FeedSourceKind.Opml)
            || (context.CredentialRequired && context.Credential is null))
        {
            return next();
        }

        var features = context.Host.Features;
        var preview = context.IsPreview;
        var binding = new Binding(context.OwnerId, preview ? null : context.Host.Id, kind,
            context.CredentialRevision, context.Credential, context.FetchAsync,
            context.User, preview ? null : context.User.Data);
        if (binding.Kind == FeedSourceKind.Opml)
        {
            features.Set<IFeedListFeature>(new ListFeature(binding));
        }
        else
        {
            features.Set<IFeedEntriesFeature>(new EntriesFeature(binding));
        }
        return next();
    }

    // Features capture only the setup they read with; the context itself isn't kept.
    private sealed record Binding(Guid OwnerId, Guid? SourceId, FeedSourceKind Kind, Guid CredentialRevision,
        IFeedCredential? Credential, Func<FeedValidators?, CancellationToken, Task<FeedResponse>> FetchAsync,
        ITayOsUser User, IUserData? Data);

    private static async Task<(FeedResponse Response, bool Unchanged, RssFeedStateUpdate? Update)> ReadAsync(
        Binding binding, CancellationToken ct)
    {
        var previous = await ReadStateAsync(binding, ct);
        var validators = previous is null ? null : new FeedValidators(previous.ValidatorUrl, previous.ETag, previous.LastModified);
        await binding.User.Providers.RequireEnabledAsync(Registration, ct);
        var response = await binding.FetchAsync(validators, ct);
        if (response.Partial)
        {
            throw new FeedInputException(binding.Kind == FeedSourceKind.Opml ? "The OPML response was incomplete." : "The feed response was incomplete.");
        }
        var hash = response.NotModified
            ? previous?.DocumentHash ?? throw new FeedInputException("The server returned an unexpected not-modified response.")
            : HashDocument(binding.Kind, response);
        var update = binding.SourceId is { } id
            ? new RssFeedStateUpdate(binding.OwnerId, id, binding.Kind, binding.CredentialRevision, response.Validators, hash) : null;
        return (response, response.NotModified || hash == previous?.DocumentHash, update);
    }

    private static async Task<RssFeedState?> ReadStateAsync(Binding binding, CancellationToken ct)
    {
        if (binding.SourceId is not { } id)
        {
            return null;
        }

        var data = binding.Data ?? throw new InvalidOperationException("A followed RSS source requires owner data.");
        await using var db = await data.CreateDbContextAsync(ct);
        if (db.CurrentOwnerId != binding.OwnerId)
        {
            throw new InvalidOperationException("RSS state reads require the source owner's context.");
        }
        return await RssFeedStateUpdate.ForSource(db, id, binding.Kind).AsNoTracking()
            .SingleOrDefaultAsync(row => row.CredentialRevision == binding.CredentialRevision, ct);
    }

    private static string HashDocument(FeedSourceKind kind, FeedResponse response)
    {
        if (kind == FeedSourceKind.Opml)
        {
            return Convert.ToHexString(SHA256.HashData(response.Body));
        }

        // The effective URL and charset affect the parsed entries even when the bytes are unchanged.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new { response.FinalUrl, response.Charset }));
        hash.AppendData(response.Body);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed class EntriesFeature(Binding binding) : IFeedEntriesFeature
    {
        public IntegrationProvider Provider => Registration;

        public async Task<FeedRead<FeedItem, FeedMetadata>> ReadAsync(CancellationToken ct)
        {
            var (response, unchanged, update) = await RssFeedProvider.ReadAsync(binding, ct);
            if (unchanged)
            {
                return new(response.CanonicalUrl, null, null, update, response.FromInternalFeed);
            }

            var (metadata, entries) = FeedXml.ReadDocument(response.Body, response.FinalUrl, response.Charset, binding.Credential);
            return new(response.CanonicalUrl, entries, metadata, update, response.FromInternalFeed);
        }
    }

    private sealed class ListFeature(Binding binding) : IFeedListFeature
    {
        public async Task<FeedRead<OpmlEntry, string>> ReadAsync(CancellationToken ct)
        {
            var (response, unchanged, update) = await RssFeedProvider.ReadAsync(binding, ct);
            if (unchanged)
            {
                return new(response.CanonicalUrl, null, null, update, response.FromInternalFeed);
            }

            var (title, entries) = FeedXml.ReadOpmlDocument(response.Body, response.Charset);
            return new(response.CanonicalUrl, entries, title, update, response.FromInternalFeed);
        }
    }
}
