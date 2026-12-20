using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

/// <summary>
/// Lists the owner's supported publishers and manages the ones they add, which pass the same validation as configured
/// ones. Taylor OS doesn't sign in to publishers, so their articles use the feed excerpt.
/// </summary>
internal sealed class NewsPublisherSettings(
    NewsPublisherCatalog catalog,
    NewsFetchCancellation fetches,
    ICurrentUser currentUser,
    INewsPublisherEntries? entries = null) : INewsPublisherSettings
{
    private Guid Owner => currentUser.User.Id;

    public bool CanAddPublishers => entries is not null;

    public async Task<List<NewsPublisherView>> ListAsync(CancellationToken ct) =>
        (await catalog.ForCurrentUserAsync(ct)).All.Select(publisher =>
            new NewsPublisherView(publisher.Id, publisher.Name, publisher.Origin, publisher.AuthorizedApiUrl)
            {
                IsCustom = publisher.IsCustom,
                SignInUrl = publisher.SignInUrl,
                NavigationOrigins = [.. publisher.NavigationOrigins.Where(origin => origin != publisher.Origin)]
            }).ToList();

    public async Task AddAsync(NewsPublisherInput input, CancellationToken ct)
    {
        var store = Entries();
        var entry = Validate(NewsPublisherCatalog.NewId(), input);
        EnsureNotConfigured(entry);
        EnsureSaved(await store.AddAsync(entry, ct), entry);
    }

    public async Task UpdateAsync(string publisherId, NewsPublisherInput input, CancellationToken ct)
    {
        var store = Entries();
        if (catalog.Configured.Find(publisherId) is not null)
        {
            throw new FeedInputException("Configured publishers can't be changed here. Update News:Publishers instead.");
        }
        var entry = Validate(publisherId, input);
        EnsureNotConfigured(entry);
        EnsureSaved(await store.UpdateAsync(entry, ct), entry);
        fetches.CancelOwner(Owner);
    }

    public async Task<bool> RemoveAsync(string publisherId, CancellationToken ct)
    {
        var store = Entries();
        if (catalog.Configured.Find(publisherId) is not null)
        {
            throw new FeedInputException("Configured publishers can't be removed here. Update News:Publishers instead.");
        }
        var removed = await store.RemoveAsync(publisherId, ct);
        if (removed)
        {
            fetches.CancelOwner(Owner);
        }
        return removed;
    }

    private INewsPublisherEntries Entries() =>
        entries ?? throw new FeedInputException("Adding publishers isn't available in this host.");

    private static NewsPublisherEntry Validate(string id, NewsPublisherInput input)
    {
        try
        {
            return NewsPublisherCatalog.ValidateEntry(id, input);
        }
        catch (FormatException ex)
        {
            throw new FeedInputException(ex.Message);
        }
    }

    private void EnsureNotConfigured(NewsPublisherEntry entry)
    {
        if (catalog.Configured.ContainsOrigin(entry.Origin))
        {
            throw new FeedInputException($"{entry.Origin} is already a configured publisher.");
        }
    }

    private static void EnsureSaved(NewsPublisherChange change, NewsPublisherEntry entry) => _ = change switch
    {
        NewsPublisherChange.Saved => true,
        NewsPublisherChange.Missing => throw new FeedInputException("This publisher was already removed."),
        NewsPublisherChange.DuplicateOrigin => throw new FeedInputException($"You already added a publisher for {entry.Origin}."),
        NewsPublisherChange.Limit => throw new FeedInputException(
            $"You can add up to {NewsPublisherStore.MaxPublishers} publishers. Remove one to add another."),
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };
}
