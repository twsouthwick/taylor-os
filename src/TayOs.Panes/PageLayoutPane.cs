using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Cards;
using TayOs.Components.Panes.Layout;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>Loads an owner's saved layout and only the card blocks placed on that page.</summary>
public abstract class PageLayoutPane : ControlPane
{
    [Inject] private PageBlockCatalog Catalog { get; set; } = default!;
    [Inject] private ILogger<PageLayoutPane> Logger { get; set; } = default!;
    [Inject] protected IPaneFailures Failures { get; private set; } = default!;

    private readonly Dictionary<string, CardRead> _cards = new(StringComparer.Ordinal);
    private ITayOsUser? _user;
    private Guid? _owner;
    private int _layoutRead;
    private bool _layoutUnavailable;

    protected abstract string PageId { get; }
    protected abstract PageLayout DefaultLayout { get; }
    protected PageLayout? SavedLayout { get; private set; }
    protected IReadOnlyList<PageBlockEntry> PageBlocks => Catalog.Blocks;

    protected override Task OnParametersSetAsync()
    {
        var user = User;
        var owner = Context.OwnerId;
        if (ReferenceEquals(user, _user) && owner == _owner)
            return Task.CompletedTask;

        _user = user;
        _owner = owner;
        SavedLayout = null;
        _layoutUnavailable = false;
        _cards.Clear();
        if (user is null || owner is not { } currentOwner || currentOwner != user.Id)
            return Task.CompletedTask;

        Watch(IUserPageLayouts.Changed(PageId), () => ReloadLayoutAsync(user, currentOwner));
        return ReloadLayoutAsync(user, currentOwner);
    }

    private bool IsCurrent(ITayOsUser user, Guid owner) =>
        !Lifetime.IsCancellationRequested && ReferenceEquals(User, user) && user.Id == owner && Context.OwnerId == owner;

    private async Task ReloadLayoutAsync(ITayOsUser user, Guid owner)
    {
        if (!IsCurrent(user, owner))
            return;
        var version = ++_layoutRead;
        var layout = SavedLayout;
        var unavailable = false;
        try
        {
            layout = await user.PageLayouts.GetAsync(PageId, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not read the saved layout for {PageId} ({FailureType}).", PageId, ex.GetType().Name);
            unavailable = true;
        }

        if (version != _layoutRead || !IsCurrent(user, owner))
            return;
        SavedLayout = layout;
        _layoutUnavailable = unavailable;
        var selected = (SavedLayout ?? DefaultLayout).BlockIds.ToHashSet(StringComparer.Ordinal);
        foreach (var (id, read) in _cards)
        {
            if (!selected.Contains(id))
                read.Control = null;
        }

        var loads = new List<Task>();
        foreach (var id in selected)
        {
            if (Catalog.Find(id) is not CardPageBlock entry)
                continue;
            if (!_cards.TryGetValue(id, out var read))
            {
                _cards.Add(id, read = new());
                var watched = read;
                Watch(entry.Block.RefreshTopics, () => ReadCardAsync(user, owner, entry, watched));
            }
            if (read.Control is null)
                loads.Add(ReadCardAsync(user, owner, entry, read));
        }
        await Task.WhenAll(loads);
    }

    private async Task ReadCardAsync(ITayOsUser user, Guid owner, CardPageBlock entry, CardRead read)
    {
        var id = entry.Info.Id;
        bool CanRead() => IsCurrent(user, owner) && _cards.GetValueOrDefault(id) == read
            && (SavedLayout ?? DefaultLayout).Contains(id);

        if (!CanRead())
            return;
        try
        {
            await read.Gate.WaitAsync(Lifetime);
            try
            {
                if (!CanRead())
                    return;
                PaneControl? control;
                try
                {
                    var card = await entry.Block.GetCardAsync(user, Lifetime);
                    control = card is null ? null : new PaneCardControl(id, PaneRegion.Main, card) { Actions = CardActions };
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !Lifetime.IsCancellationRequested)
                {
                    Logger.LogWarning(ex, "Page block {BlockId} failed to load; showing its fallback text.", id);
                    control = new PaneTextControl(id, PaneRegion.Main, string.IsNullOrWhiteSpace(entry.Block.FallbackText)
                        ? "This card couldn't be loaded." : entry.Block.FallbackText);
                }

                if (CanRead())
                    read.Control = control;
            }
            finally
            {
                read.Gate.Release();
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
    }

    protected PaneControl? ResolvePageBlock(string id, IReadOnlyDictionary<string, PaneControl> typedBlocks) =>
        Catalog.Find(id) switch
        {
            PaneControlPageBlock pane => pane.Control,
            TypedPageBlock => typedBlocks.GetValueOrDefault(id),
            CardPageBlock when _owner == Context.OwnerId && ReferenceEquals(_user, User)
                && User?.Id == _owner => _cards.GetValueOrDefault(id)?.Control,
            _ => null,
        };

    protected PaneControl RenderPageLayout(PageLayout layout, IReadOnlyDictionary<string, PaneControl> typedBlocks) =>
        PaneControl.For<PageLayoutControl, PageLayoutControl.Content>("page-layout", PaneRegion.Main,
            new(layout, layout.BlockIds.Select(id => ResolvePageBlock(id, typedBlocks))
                .OfType<PaneControl>().Where(control => control.Visible).ToDictionary(control => control.Id, StringComparer.Ordinal)));

    protected PaneControl? PageLayoutNotice => !_layoutUnavailable ? null :
        new PaneStateControl("page-layout-unavailable", PaneRegion.Top, PaneStateKind.Notice,
            SavedLayout is null ? "The saved layout couldn't be loaded. Showing the default layout."
                : "The saved layout couldn't be refreshed. Showing the last loaded layout.",
            new("Try again", Handle(() => _user is { } user && _owner is { } owner
                ? ReloadLayoutAsync(user, owner)
                : Task.CompletedTask)));

    private sealed class CardRead
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public PaneControl? Control { get; set; }
    }
}
