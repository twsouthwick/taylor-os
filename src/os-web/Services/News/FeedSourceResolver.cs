using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;
using TayOs.Data;
using TayOs.Models;

namespace TayOs.Services.News;

internal sealed class FeedSourceResolver(IUserDbContextFactory contexts, INewsFetchCredentials credentials,
    IOwnerChanges changes, FeedSourceBinder binder) : IUserFeeds
{
    public async Task<IFeedSource?> GetAsync(Guid id, CancellationToken ct)
    {
        var changed = changes.Watch(ChangeTopic.FeedSources);
        await using var db = await contexts.CreatePlatformDbContextAsync(ct);
        var feed = await db.NewsSubscriptions.AsNoTracking().Where(feed => feed.Id == id)
            .Select(feed => new
            {
                feed.FeedUrl, feed.Title, feed.CredentialRevision, feed.FeedSignInRequired, feed.IsPaused,
                Origin = db.NewsCredentials.Where(row => row.SubscriptionId == id && row.Use == NewsCredentialUse.Feed)
                    .Select(row => row.Origin).FirstOrDefault()
            }).SingleOrDefaultAsync(ct);
        if (feed is not null)
        {
            var credential = !feed.IsPaused && !feed.FeedSignInRequired && feed.Origin is { } origin
                ? await ReadCredentialAsync(credentials, id, feed.CredentialRevision, origin, ct) : null;
            return binder.Bind(FeedSourceKind.Feed, FeedAddress.Parse(feed.FeedUrl), id, feed.Title, changed,
                feed.CredentialRevision, feed.FeedSignInRequired || feed.Origin is not null, credential, feed.IsPaused);
        }

        var list = await db.NewsOpmlLists.AsNoTracking().Where(list => list.Id == id)
            .Select(list => new { list.Url, list.Title }).SingleOrDefaultAsync(ct);
        return list is null ? null : binder.Bind(FeedSourceKind.Opml, FeedAddress.Parse(list.Url), id, list.Title, changed);
    }

    internal static async Task<NewsRequestCredential?> ReadCredentialAsync(INewsFetchCredentials credentials, Guid id,
        Guid revision, string origin, CancellationToken ct) =>
        await credentials.ReadForFetchAsync(id, revision, NewsCredentialUse.Feed, origin, ct) is { } input
            ? new(origin, input, token => credentials.IsCurrentAsync(id, revision, NewsCredentialUse.Feed, origin, token))
            : null;
}

internal sealed class PausedFeedSource
{
    internal static PausedFeedSource Instance { get; } = new();

    private PausedFeedSource() { }
}

/// <summary>Marks a source whose feed credential is required but couldn't be read, so the owner must sign in again.</summary>
internal sealed class FeedSignInRequired
{
    internal static FeedSignInRequired Instance { get; } = new();

    private FeedSignInRequired() { }
}

internal sealed class FeedSourceBinder(ICurrentUser currentUser, PublicHttpFetcher fetcher, IServiceProvider services)
{
    internal IFeedSource Bind(FeedSourceKind kind, Uri url, Guid? id = null, string? title = null, IChangeToken? changed = null,
        Guid revision = default, bool credentialRequired = false, NewsRequestCredential? credential = null, bool paused = false)
    {
        var owner = currentUser.User.Id;
        var binding = new FeedBinding(owner, id, kind, url, revision, credentialRequired, credential,
            async (validators, ct) =>
            {
                var response = await fetcher.FetchSubscriptionAsync(owner, url, ct, validators, credential);
                if ((id is not null || credential is not null) && kind == FeedSourceKind.Feed && !response.NotModified
                    && await ArticleReader.IsFeedLoginAsync(response, ct))
                {
                    throw new FeedInputException(NewsCredentialStore.SignInReason, status: 401);
                }
                return response;
            });
        return Bind(binding, title, changed, paused);
    }

    private IFeedSource Bind(FeedBinding binding, string? title = null, IChangeToken? changed = null, bool paused = false)
    {
        var features = new FeatureCollection();
        if (paused)
        {
            features.Set(PausedFeedSource.Instance);
        }
        else if (binding.CredentialRequired && binding.Credential is null)
        {
            features.Set(FeedSignInRequired.Instance);
        }
        if (services.GetKeyedService<IFeedProvider>(binding.Kind.Id) is { } provider)
        {
            if (!paused && provider.CanRead(binding))
            {
                provider.BindFeatures(binding, features);
            }
        }

        return new BoundFeedSource(binding.SourceId ?? Guid.Empty, binding.Kind, binding.Url, title ?? binding.Url.Host,
            new ReadOnlyFeatureCollection(features), changed ?? NullChangeToken.Singleton);
    }

    internal Task<FeedRead<OpmlEntry, string>> ReadUploadedOpmlAsync(byte[] document, CancellationToken ct)
    {
        var url = new Uri("file:///upload.opml");
        var binding = new FeedBinding(currentUser.User.Id, null, FeedSourceKind.Opml, url, Guid.Empty, false, null,
            (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new FeedResponse(url, url, document, null, new(url.AbsoluteUri, null, null)));
            });
        return Bind(binding).Features.GetRequiredFeature<IFeedListFeature>().ReadAsync(ct);
    }

    internal async Task<ValidatedFeed> ValidateFeedAsync(Uri url, CancellationToken ct)
    {
        var result = await Bind(FeedSourceKind.Feed, url).Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(ct);
        return new(result.CanonicalUrl.AbsoluteUri, result.Metadata
            ?? throw new FeedInputException("The feed returned no metadata."));
    }

    private sealed record BoundFeedSource(Guid Id, FeedSourceKind Kind, Uri Url, string Title,
        IFeatureCollection Features, IChangeToken ChangeToken) : IFeedSource;
}
