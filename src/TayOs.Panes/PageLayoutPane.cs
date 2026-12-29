using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Cards;
using TayOs.Components.Panes.Layout;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes;

/// <summary>
/// Loads an owner's saved layout and only the card blocks placed on that page, and edits that layout. Editing starts from
/// the saved layout or, for an uncustomized page, <see cref="DefaultLayout"/>. Save stores the draft for the page, and
/// Reset removes the saved layout so the page shows its default presentation again.
/// </summary>
public abstract class PageLayoutPane : ControlPane
{
    [Inject] private PageBlockCatalog Catalog { get; set; } = default!;
    [Inject] private ILogger<PageLayoutPane> Logger { get; set; } = default!;
    [Inject] protected IPaneFailures Failures { get; private set; } = default!;

    private readonly Dictionary<string, CardRead> _cards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PageBlockPresence> _presence = new(StringComparer.Ordinal);
    private ITayOsUser? _user;
    private Guid? _owner;
    private int _layoutRead;
    private bool _layoutUnavailable;
    private bool _layoutLoaded;
    private PageLayout? _draft;
    private string? _editFocusFallback;
    private string? _announcement;
    private string? _editFocus;
    private int _editFocusRequest;
    private int _commandFocusRequest;
    private string? _editError;
    private string? _commandStatus;
    private bool _saving;

    protected abstract string PageId { get; }
    protected abstract PageLayout DefaultLayout { get; }
    protected PageLayout? SavedLayout { get; private set; }
    protected IReadOnlyList<PageBlockEntry> PageBlocks => Catalog.Blocks;

    /// <summary>Whether the owner is editing this page's layout. The page shows the editor instead of its blocks.</summary>
    protected bool IsEditingLayout => _draft is not null;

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
        _layoutLoaded = false;
        _draft = null;
        _editError = null;
        _commandStatus = null;
        _saving = false;
        _cards.Clear();
        _presence.Clear();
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
        _layoutLoaded |= !unavailable;
        await LoadSelectedCardsAsync(user, owner);
    }

    /// <summary>Loads blocks newly selected by a change to <see cref="DefaultLayout"/>, such as page metadata arriving after the layout.</summary>
    protected Task RefreshSelectedBlocksAsync() =>
        _user is { } user && _owner is { } owner && IsCurrent(user, owner) && _layoutRead > 0
            ? LoadSelectedCardsAsync(user, owner, onlyNew: true)
            : Task.CompletedTask;

    // The page's layout decides which card blocks load. While editing, every catalog card loads so the picker knows
    // which ones are unavailable.
    private bool IsSelected(string id) => (SavedLayout ?? DefaultLayout).Contains(id) || _draft is not null;

    private async Task LoadSelectedCardsAsync(ITayOsUser user, Guid owner, bool onlyNew = false)
    {
        var selected = (SavedLayout ?? DefaultLayout).BlockIds
            .Concat(_draft is null ? [] : Catalog.Blocks.OfType<CardPageBlock>().Select(block => block.Info.Id))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (id, read) in _cards)
        {
            if (!selected.Contains(id))
            {
                read.Control = null;
                read.Loaded = false;
            }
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
            if (read.Control is null && !(onlyNew && read.Loaded))
                loads.Add(ReadCardAsync(user, owner, entry, read));
        }
        loads.Add(OnPageBlocksSelectedAsync());
        await Task.WhenAll(loads);
    }

    /// <summary>
    /// Runs after the page's layout or edit mode changes which blocks are selected, so a page can load its own typed blocks
    /// only once <see cref="IsPageBlockSelected"/> reports them placed.
    /// </summary>
    protected virtual Task OnPageBlocksSelectedAsync() => Task.CompletedTask;

    /// <summary>Whether the page's layout places <paramref name="id"/>. While editing, every block counts as selected.</summary>
    protected bool IsPageBlockSelected(string id) => IsSelected(id);

    private async Task ReadCardAsync(ITayOsUser user, Guid owner, CardPageBlock entry, CardRead read)
    {
        var id = entry.Info.Id;
        bool CanRead() => IsCurrent(user, owner) && _cards.GetValueOrDefault(id) == read && IsSelected(id);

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
                {
                    read.Control = control;
                    read.Loaded = true;
                }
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

    /// <param name="hidden">Keeps the blocks mounted but not shown, such as behind an empty state, so they can come back.</param>
    protected PaneControl RenderPageLayout(PageLayout layout, IReadOnlyDictionary<string, PaneControl> typedBlocks,
        PageLayoutStyle? style = null, bool hidden = false) =>
        PaneControl.For<PageLayoutControl, PageLayoutControl.Content>("page-layout", PaneRegion.Main,
            new(layout, ResolvedBlocks(layout, typedBlocks)) { Style = style, Hidden = hidden, Presence = Presence });

    // Blocks report whether they render anything after loading; a change re-renders the page.
    private PageBlockPresence Presence(string id)
    {
        if (!_presence.TryGetValue(id, out var presence))
            _presence.Add(id, presence = new(() => _ = InvokeAsync(StateHasChanged)));
        return presence;
    }

    private bool IsAbsent(string id) => _presence.GetValueOrDefault(id)?.IsAbsent == true;

    private Dictionary<string, PaneControl> ResolvedBlocks(PageLayout layout, IReadOnlyDictionary<string, PaneControl> typedBlocks) =>
        layout.BlockIds.Select(id => ResolvePageBlock(id, typedBlocks))
            .OfType<PaneControl>().Where(control => control.Visible).ToDictionary(control => control.Id, StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="layout"/> has nothing to show: none of its blocks resolve to a visible control and none is a
    /// card still loading. It's false until the saved layout first loads.
    /// </summary>
    protected bool ShowsNoBlocks(PageLayout layout, IReadOnlyDictionary<string, PaneControl> typedBlocks) =>
        _layoutLoaded && ResolvedBlocks(layout, typedBlocks).Keys.All(IsAbsent)
        && !layout.BlockIds.Any(id => Catalog.Find(id) is CardPageBlock && _cards.GetValueOrDefault(id) is not { Loaded: true });

    /// <summary>Opens the layout editor, or null while the saved layout can't be edited.</summary>
    protected PaneButton? EditLayoutAction => CanEditLayout ? new("Edit", Handle(StartEditing)) { Kind = PaneActionKind.Primary } : null;

    protected PaneControl? PageLayoutNotice => !_layoutUnavailable ? null :
        new PaneStateControl("page-layout-unavailable", PaneRegion.Top, PaneStateKind.Notice,
            SavedLayout is null ? "The saved layout couldn't be loaded. Showing the default layout."
                : "The saved layout couldn't be refreshed. Showing the last loaded layout.",
            new("Try again", Handle(() => _user is { } user && _owner is { } owner
                ? ReloadLayoutAsync(user, owner)
                : Task.CompletedTask)));

    /// <summary>
    /// The page's layout command (Edit layout, or Save, Cancel and Reset while editing) and, while editing, the editor in
    /// <see cref="PaneRegion.Main"/>. <paramref name="typedBlocks"/> are the page's own blocks, used to mark unavailable ones.
    /// </summary>
    protected IEnumerable<PaneControl> DescribeLayoutEditing(IReadOnlyDictionary<string, PaneControl> typedBlocks)
    {
        var editable = CanEditLayout;
        yield return PaneControl.For<PageLayoutCommands, PageLayoutCommands.Content>("page-layout-commands", PaneRegion.CommandActions,
            new(DisplayTitle, _draft is not null, editable, SavedLayout is not null, _saving, _commandStatus, _commandFocusRequest,
                Handle(StartEditing), Handle(SaveLayoutAsync), Handle(CancelEditing), Handle(ResetLayoutAsync)));

        if (_draft is not { } draft)
            yield break;
        var blocks = PageBlocks.Select(block => new PageLayoutEditor.Block(block.Info.Id, block.Info.Title,
            IsAvailable(block, typedBlocks))).ToArray();
        yield return PaneControl.For<PageLayoutEditor, PageLayoutEditor.Content>("page-layout-editor", PaneRegion.Main,
            new(DisplayTitle, draft, blocks, _announcement, _editFocus, _editFocusRequest, _editError, Handle<PageLayoutEdit>(EditLayoutAsync))
                { FocusFallback = _editFocusFallback });
    }

    // Editing needs the saved layout, so a pending or failed read can't overwrite a customization with the default.
    private bool CanEditLayout => _layoutLoaded && !_layoutUnavailable && _user is { } user && _owner is { } owner && IsCurrent(user, owner);

    private bool IsAvailable(PageBlockEntry block, IReadOnlyDictionary<string, PaneControl> typedBlocks) => block switch
    {
        // A card that hasn't loaded yet counts as available until it reports otherwise.
        CardPageBlock => _cards.GetValueOrDefault(block.Info.Id) is not { Loaded: true, Control: null },
        _ => ResolvePageBlock(block.Info.Id, typedBlocks) is { Visible: true } && !IsAbsent(block.Info.Id),
    };

    private Task StartEditing()
    {
        if (!CanEditLayout || _user is not { } user || _owner is not { } owner)
            return Task.CompletedTask;
        _draft = SavedLayout ?? DefaultLayout;
        _editError = null;
        _commandStatus = null;
        _announcement = $"Editing the {DisplayTitle} layout.";
        _editFocus = PageLayoutEdits.HeadingFocus;
        _editFocusFallback = null;
        _editFocusRequest++;
        return LoadSelectedCardsAsync(user, owner, onlyNew: true);
    }

    private Task EditLayoutAsync(PageLayoutEdit edit)
    {
        if (_draft is not { } draft || _saving || _user is not { } user || _owner is not { } owner || !IsCurrent(user, owner))
            return Task.CompletedTask;
        if (PageLayoutEdits.Apply(draft, edit, id => Catalog.Find(id)?.Info.Title ?? id) is not { } result)
            return Task.CompletedTask;
        _draft = result.Layout;
        _announcement = result.Announcement;
        _editFocus = result.Focus;
        _editFocusFallback = result.FocusFallback;
        _editFocusRequest++;
        _editError = null;
        return Task.CompletedTask;
    }

    private async Task SaveLayoutAsync()
    {
        if (_draft is not { } draft || _saving || _user is not { } user || _owner is not { } owner || !IsCurrent(user, owner))
            return;
        _saving = true;
        _editError = null;
        try
        {
            await user.PageLayouts.SaveAsync(PageId, draft, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not save the layout for {PageId} ({FailureType}).", PageId, ex.GetType().Name);
            _editError = "The layout couldn't be saved. Your changes are still here, so try again.";
            return;
        }
        finally
        {
            _saving = false;
        }

        if (!IsCurrent(user, owner))
            return;
        SavedLayout = draft;
        FinishEditing("Layout saved.");
        await LoadSelectedCardsAsync(user, owner);
    }

    private Task CancelEditing()
    {
        if (_draft is null || _saving)
            return Task.CompletedTask;
        FinishEditing("Layout changes discarded.");
        return _user is { } user && _owner is { } owner && IsCurrent(user, owner)
            ? LoadSelectedCardsAsync(user, owner)
            : Task.CompletedTask;
    }

    private async Task ResetLayoutAsync()
    {
        if (_draft is null || _saving || SavedLayout is null || _user is not { } user || _owner is not { } owner || !IsCurrent(user, owner))
            return;
        _saving = true;
        _editError = null;
        try
        {
            await user.PageLayouts.ResetAsync(PageId, Lifetime);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not reset the layout for {PageId} ({FailureType}).", PageId, ex.GetType().Name);
            _editError = "The layout couldn't be reset. Try again.";
            return;
        }
        finally
        {
            _saving = false;
        }

        if (!IsCurrent(user, owner))
            return;
        SavedLayout = null;
        FinishEditing("Layout reset to the default.");
        await LoadSelectedCardsAsync(user, owner);
    }

    private void FinishEditing(string status)
    {
        _draft = null;
        _editError = null;
        _announcement = null;
        _commandStatus = status;
        _commandFocusRequest++;
    }

    private sealed class CardRead
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public PaneControl? Control { get; set; }
        public bool Loaded { get; set; }
    }
}
