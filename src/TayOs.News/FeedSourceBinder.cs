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
/// and for unsaved previews. The binder ties the fetch to the owner, URL and current credential.
/// </summary>
internal sealed class FeedSourceBinder(ITayOsUser user, PublicHttpFetcher fetcher, IServiceProvider services) : INewsFeedValidator
{
    /// <summary>Binds a followed source. A paused source, or one whose required credential is null, binds no read features.</summary>
    internal ValueTask<IFeedSource> BindAsync(FeedSourceKind kind, Uri url, Guid id, string title, IChangeToken changed,
        CancellationToken ct, Guid revision = default, bool credentialRequired = false, NewsRequestCredential? credential = null,
        bool paused = false, Func<CancellationToken, Task<bool>>? canRead = null)
    {
        var owner = user.Id;
        return BindAsync(new Source(id, kind, url, title, CreateFeatures(), changed), revision,
            credentialRequired, credential, paused, async (validators, token) =>
            {
                if (canRead is not null && !await canRead(token))
                    throw new FeedInputException("This source is no longer active.");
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
        var source = await BindAsync(new Source(Guid.Empty, FeedSourceKind.Opml, url, url.Host, CreateFeatures(),
            NullChangeToken.Singleton), Guid.Empty, false, null, false, (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new FeedResponse(url, url, document, null, new(url.AbsoluteUri, null, null)));
            }, ct);
        try
        {
            return await source.Features.GetRequiredFeature<IFeedListFeature>().ReadAsync(ct);
        }
        catch (ProviderDisabledException ex)
        {
            throw new FeedInputException(ex.Message);
        }
        finally
        {
            await FeatureHostLifetime.ReleaseAsync(source);
        }
    }

    internal async Task<ValidatedFeed> ValidateFeedAsync(Uri url, CancellationToken ct)
    {
        var source = await PreviewAsync(FeedSourceKind.Feed, url, ct);
        try
        {
            var result = await source.Features.GetRequiredFeature<IFeedEntriesFeature>().ReadAsync(ct);
            return new(result.CanonicalUrl.AbsoluteUri, result.Metadata
                ?? throw new FeedInputException("The feed returned no metadata."));
        }
        finally
        {
            await FeatureHostLifetime.ReleaseAsync(source);
        }
    }

    internal async Task<ValidatedFeed> ValidateFeedInputAsync(Uri url, CancellationToken ct)
    {
        try
        {
            return await ValidateFeedAsync(url, ct);
        }
        catch (ProviderDisabledException ex)
        {
            throw new FeedInputException(ex.Message);
        }
    }

    Task<ValidatedFeed> INewsFeedValidator.ValidateFeedAsync(string url, CancellationToken ct) =>
        ValidateFeedInputAsync(PublicHttpFetcher.ParseUrl(url), ct);

    private async ValueTask<IFeedSource> BindAsync(Source source, Guid revision, bool credentialRequired,
        NewsRequestCredential? credential, bool paused, Func<FeedValidators?, CancellationToken, Task<FeedResponse>> fetch,
        CancellationToken ct)
    {
        source.Features.Set(new NewsFeedBinding(revision));
        await services.GetRequiredService<IFeatureChain<IFeedFeatureContext>>().AddFeaturesAsync(
            new NewsFeedContext(source, services, user, revision, credentialRequired, credential, fetch, paused), ct);
        return source;
    }

    private IFeatureCollection CreateFeatures() => services.GetRequiredService<FeatureHostLifetime>().CreateFeatures();

    private sealed record Source(Guid Id, FeedSourceKind Kind, Uri Url, string Title, IFeatureCollection Features,
        IChangeToken ChangeToken) : IFeedSource;
}

/// <summary>The context News creates for each source.</summary>
internal sealed record NewsFeedContext(IFeedSource Host, IServiceProvider Services, ITayOsUser User, Guid CredentialRevision,
    bool CredentialRequired, IFeedCredential? Credential,
    Func<FeedValidators?, CancellationToken, Task<FeedResponse>> Fetch, bool Paused) : IFeedFeatureContext
{
    public Guid OwnerId => User.Id;

    public Task<FeedResponse> FetchAsync(FeedValidators? validators, CancellationToken ct) => Fetch(validators, ct);

    // Keep the credential and transport out of logs and exception messages.
    public override string ToString() => $"{nameof(NewsFeedContext)} {{ {Host.Kind.Label} }}";
}

internal sealed class NewsFeedReadPolicy : IFeatureProvider<IFeedFeatureContext>
{
    public async ValueTask AddFeaturesAsync(IFeedFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        await next();
        if (context is NewsFeedContext { Paused: true })
            MarkUnreadable(context.Host.Features, PausedFeedSource.Instance);
        else if (context.CredentialRequired && context.Credential is null)
            MarkUnreadable(context.Host.Features, FeedSignInRequired.Instance);
    }

    private static void MarkUnreadable<TMarker>(IFeatureCollection features, TMarker marker) where TMarker : class
    {
        features.Set(marker);
        features.Set<IFeedEntriesFeature>(null);
        features.Set<IFeedListFeature>(null);
    }
}

internal static class FeedSourceLinks
{
    extension(ITayOsBuilder tayOs)
    {
        /// <summary>Registers the user-owned News stores and followed sources, and the feed read policy.</summary>
        internal ITayOsBuilder AddNewsFeedSources() =>
            tayOs.AddFeatureProvider<IUserFeatureContext, NewsUserLink>()
                .AddFeatureProvider<IUserFeatureContext, UserFeedsLink>()
                .AddFeaturePolicy<IFeedFeatureContext, NewsFeedReadPolicy>();
    }
}
