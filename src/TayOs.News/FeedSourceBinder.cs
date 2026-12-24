using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace TayOs.News;

/// <summary>Marks a paused source, which binds no read features.</summary>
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

/// <summary>Records the credential revision a source was bound with, so a save is fenced against that revision.</summary>
internal sealed record NewsFeedBinding(Guid CredentialRevision);

/// <summary>
/// Creates feed sources and runs the <see cref="IFeedFeatureContext"/> chain for them, for the owner's followed sources
/// and for unsaved previews. The platform binds the fetch to the owner, URL and current credential. After the chain,
/// a paused source, or one whose required credential couldn't be read, is marked and left unreadable, so no link at
/// any order can make it readable.
/// </summary>
internal sealed class FeedSourceBinder(ICurrentUser currentUser, PublicHttpFetcher fetcher, IServiceProvider services)
{
    /// <summary>Binds a followed source. A paused source, or one whose required credential is null, binds no read features.</summary>
    internal ValueTask<IFeedSource> BindAsync(FeedSourceKind kind, Uri url, Guid id, string title, IChangeToken changed,
        CancellationToken ct, Guid revision = default, bool credentialRequired = false, NewsRequestCredential? credential = null,
        bool paused = false)
    {
        var owner = currentUser.User.Id;
        return BindAsync(new Source(id, kind, url, title, new FeatureCollection(), changed), owner, revision,
            credentialRequired, credential, paused, async (validators, token) =>
            {
                var response = await fetcher.FetchSubscriptionAsync(owner, url, token, validators, credential);
                if ((id != Guid.Empty || credential is not null) && kind == FeedSourceKind.Feed && !response.NotModified
                    && await ArticleReader.IsFeedLoginAsync(response, token))
                {
                    throw new FeedInputException(NewsCredentialStore.SignInReason, status: 401);
                }
                return response;
            }, ct);
    }

    /// <summary>Binds an unsaved preview of a URL, which reads and writes no stored provider state.</summary>
    internal ValueTask<IFeedSource> PreviewAsync(FeedSourceKind kind, Uri url, CancellationToken ct) =>
        BindAsync(kind, url, Guid.Empty, url.Host, NullChangeToken.Singleton, ct);

    internal async Task<FeedRead<OpmlEntry, string>> ReadUploadedOpmlAsync(byte[] document, CancellationToken ct)
    {
        var url = new Uri("file:///upload.opml");
        var source = await BindAsync(new Source(Guid.Empty, FeedSourceKind.Opml, url, url.Host, new FeatureCollection(),
            NullChangeToken.Singleton), currentUser.User.Id, Guid.Empty, false, null, false, (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new FeedResponse(url, url, document, null, new(url.AbsoluteUri, null, null)));
            }, ct);
        return await source.Features.GetRequiredFeature<IFeedListFeature>().ReadAsync(ct);
    }

    internal async Task<ValidatedFeed> ValidateFeedAsync(Uri url, CancellationToken ct)
    {
        var source = await PreviewAsync(FeedSourceKind.Feed, url, ct);
        var result = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(ct);
        return new(result.CanonicalUrl.AbsoluteUri, result.Metadata
            ?? throw new FeedInputException("The feed returned no metadata."));
    }

    private async ValueTask<IFeedSource> BindAsync(Source source, Guid owner, Guid revision, bool credentialRequired,
        NewsRequestCredential? credential, bool paused, Func<FeedValidators?, CancellationToken, Task<FeedResponse>> fetch,
        CancellationToken ct)
    {
        source.Features.Set(new NewsFeedBinding(revision));
        if (services.GetService<IFeatureChain<IFeedFeatureContext>>() is { } chain)
        {
            await chain.AddFeaturesAsync(new NewsFeedContext(source, services, owner, revision, credentialRequired, credential,
                fetch), ct);
        }
        if (paused)
        {
            source.Features.MarkUnreadable(PausedFeedSource.Instance);
        }
        else if (credentialRequired && credential is null)
        {
            source.Features.MarkUnreadable(FeedSignInRequired.Instance);
        }
        return source;
    }

    private sealed record Source(Guid Id, FeedSourceKind Kind, Uri Url, string Title, IFeatureCollection Features,
        IChangeToken ChangeToken) : IFeedSource;
}

/// <summary>The context News creates for each source.</summary>
internal sealed record NewsFeedContext(IFeedSource Host, IServiceProvider Services, Guid OwnerId, Guid CredentialRevision,
    bool CredentialRequired, IFeedCredential? Credential,
    Func<FeedValidators?, CancellationToken, Task<FeedResponse>> Fetch) : IFeedFeatureContext
{
    public Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct) => Fetch(validators, ct);

    // Keep the credential and transport out of logs and exception messages.
    public override string ToString() => $"{nameof(NewsFeedContext)} {{ {Host.Kind.Label} }}";
}

internal static class FeedSourceLinks
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Registers News's feed source binder and the link that adds the owner's followed sources to the user.</summary>
        internal ITayOsBuilder AddNewsFeedSources()
        {
            tayOs.Builder.Services.TryAddScoped<FeedSourceBinder>();
            return tayOs.AddFeatureProvider<IUserFeatureContext, UserFeedsLink>();
        }
    }

    extension(IFeatureCollection features)
    {
        internal void MarkUnreadable<TMarker>(TMarker marker) where TMarker : class
        {
            features.Set(marker);
            features.Set<IFeedEntriesFeature>(null);
            features.Set<IFeedListFeature>(null);
        }
    }
}
