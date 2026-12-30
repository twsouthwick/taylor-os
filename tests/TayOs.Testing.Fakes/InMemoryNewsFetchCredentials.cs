using TayOs.Services.News;

namespace TayOs.Testing.Fakes;

/// <summary>
/// One owner's saved News sign-ins. A sign-in is usable only while it's connected and was saved for the revision and
/// origin a caller asks about; it doesn't check whether the source is paused or needs sign-in. There's no encryption.
/// </summary>
public sealed class InMemoryNewsFetchCredentials : INewsFetchCredentials
{
    private readonly Lock _gate = new();
    private readonly List<Saved> _saved = [];

    private sealed record Saved(NewsCredentialView View, Guid Revision, NewsCredentialInput? Input);

    /// <summary>Saves a sign-in, replacing any for the same source and use.</summary>
    public void Set(Guid subscription, NewsCredentialUse use, string origin, Guid revision, NewsCredentialInput? input,
        NewsCredentialStatus status = NewsCredentialStatus.Connected, bool allowRemoteArticleText = false)
    {
        lock (_gate)
        {
            _saved.RemoveAll(saved => saved.View.SubscriptionId == subscription && saved.View.Use == use);
            _saved.Add(new(new(subscription, use, origin, status, allowRemoteArticleText), revision, input));
        }
    }

    internal NewsCredentialView? View(Guid subscription, NewsCredentialUse use)
    {
        lock (_gate)
            return _saved.SingleOrDefault(saved => saved.View.SubscriptionId == subscription && saved.View.Use == use)?.View;
    }

    /// <summary>Marks a connected sign-in for the origin as needing sign-in again, as a rejected credential does.</summary>
    internal void Expire(Guid subscription, NewsCredentialUse use, string? origin)
    {
        lock (_gate)
        {
            var index = _saved.FindIndex(saved => saved.View.SubscriptionId == subscription && saved.View.Use == use
                && (origin is null || saved.View.Origin == origin) && saved.View.Status == NewsCredentialStatus.Connected);
            if (index >= 0)
                _saved[index] = _saved[index] with { View = _saved[index].View with { Status = NewsCredentialStatus.SignInRequired } };
        }
    }

    public Task<IReadOnlyList<NewsCredentialView>> ListAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return Task.FromResult<IReadOnlyList<NewsCredentialView>>([.. _saved.Select(saved => saved.View)]);
    }

    public Task<IReadOnlyDictionary<Guid, NewsCredentialInput>> ReadFeedCredentialsAsync(
        IReadOnlyCollection<NewsFeedCredentialRequest> sources, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var inputs = new Dictionary<Guid, NewsCredentialInput>();
        foreach (var source in sources)
        {
            if (Find(source.SubscriptionId, source.CredentialRevision, NewsCredentialUse.Feed, source.Origin) is { } input)
                inputs[source.SubscriptionId] = input;
        }
        return Task.FromResult<IReadOnlyDictionary<Guid, NewsCredentialInput>>(inputs);
    }

    public Task<NewsCredentialInput?> ReadForFetchAsync(Guid subscription, Guid revision, NewsCredentialUse use, string origin,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Find(subscription, revision, use, origin));
    }

    public Task<bool> IsCurrentAsync(Guid subscription, Guid revision, NewsCredentialUse use, string origin, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Find(subscription, revision, use, origin) is not null);
    }

    private NewsCredentialInput? Find(Guid subscription, Guid revision, NewsCredentialUse use, string origin)
    {
        lock (_gate)
            return _saved.SingleOrDefault(saved => saved.View.SubscriptionId == subscription && saved.View.Use == use
                && saved.View.Origin == origin && saved.Revision == revision
                && saved.View.Status == NewsCredentialStatus.Connected)?.Input;
    }
}
