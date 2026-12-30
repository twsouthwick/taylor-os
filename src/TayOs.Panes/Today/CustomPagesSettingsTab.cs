using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Pages;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>The title, icon and layout style form for a new or existing page.</summary>
public sealed record CustomPageFormControl(string Id, string Title, string Name, string IconId, string StyleId, string? Error,
    bool Busy, string SaveLabel, EventCallback<string> NameChanged, EventCallback<string> IconChanged,
    EventCallback<string> StyleChanged, EventCallback Save, EventCallback Cancel)
{
    /// <summary>The templates a new page can start from; empty when editing or when none are registered.</summary>
    public IReadOnlyList<PageTemplate> Templates { get; init; } = [];

    /// <summary>The chosen template's ID, or empty for a blank page.</summary>
    public string TemplateId { get; init; } = "";
    public EventCallback<string> TemplateChanged { get; init; }
}

/// <summary>
/// Lists the owner's pages in nav order, including hidden ones, and shows the selected page's settings, or the new page
/// form, beside the list, or in place of it on narrow panes. The route holds the selection. A new page starts blank or
/// from a registered template, and a template's page can be reset to its default. Blocks are edited on each page. The
/// store keeps at least one page visible, so the last visible page can't be hidden or deleted; deleting the landing page
/// makes the next visible page the landing page.
/// </summary>
public sealed class CustomPagesSettingsTab : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<CustomPagesSettingsTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;

    // The draft key of the new page form; no page ID is empty.
    private const string NewDraft = "";

    private IReadOnlyList<CustomPage>? _pages;
    private int _loadVersion;
    private bool _loadFailed, _writing, _keepMessages;
    private PaneDestination? _destination;
    private PaneDestination _local = PagesPaneView.Destination;
    private CustomPageConfirmation _confirm;
    private string? _draftFor;
    private string _name = "", _iconId = "", _styleId = "", _templateId = "";
    private string? _formError, _writeError, _notice;
    private PaneButton? _noticeAction;

    private IUserPages? Pages => User?.Features.Get<IUserPages>();
    private bool AtLimit => _pages?.Count >= IUserPages.MaxPages;
    private bool Creating => _destination?.Section == PagesPaneView.NewSegment;
    private string? SelectedId => _destination is { Section: null, ItemId: { } id } ? id : null;
    private CustomPage? Selected => SelectedId is { } id ? _pages?.FirstOrDefault(page => page.Id == id) : null;
    private bool DetailOpen => Creating || SelectedId is not null;

    protected override string DetailBackLabel => "Back to pages";
    protected override EventCallback DetailBack => Bind(PagesPaneView.Destination, GoAsync);
    protected override string DetailLabel => Creating ? "New page" : Selected?.Title ?? "Page";

    protected override Task OnInitializedAsync()
    {
        Watch(IUserPages.Changed, LoadAsync);
        return LoadAsync();
    }

    protected override void OnParametersSet() => Apply(Navigation?.Current ?? _local);

    private void Apply(PaneDestination destination)
    {
        if (destination == _destination)
            return;
        _destination = destination;
        _confirm = CustomPageConfirmation.None;
        _formError = null;
        if (!_keepMessages)
            ClearMessages();
        _keepMessages = false;
        SyncDraft();
        if (DetailOpen)
            ShowDetail();
        else
            CloseDetail();
    }

    // Opening a page or the new page form starts its draft; reloads keep a draft as typed.
    private void SyncDraft()
    {
        if (Creating && _draftFor != NewDraft)
        {
            _draftFor = NewDraft;
            _templateId = "";
            _name = "";
            _iconId = PageIcons.All[0].Id;
            _styleId = PageLayoutStyles.Default.Id;
        }
        else if (Selected is { } page && _draftFor != page.Id)
        {
            _draftFor = page.Id;
            _templateId = "";
            _name = page.Title;
            _iconId = page.IconId;
            _styleId = page.LayoutStyleId;
        }
        else if (!DetailOpen)
        {
            _draftFor = null;
        }
    }

    private Task GoAsync(PaneDestination destination)
    {
        if (Navigation is { Navigate.HasDelegate: true } navigation)
            return navigation.Navigate.InvokeAsync(destination);
        _local = destination;
        Apply(destination);
        return Task.CompletedTask;
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("pages-help", PaneRegion.Intro,
            $"Your pages come first in the dashboard menu, in this order. Save up to {IUserPages.MaxPages} pages; edit each page's blocks on the page itself.");
        var messages = DetailOpen ? PaneRegion.Detail : PaneRegion.Top;
        if (_writeError is { } error)
            yield return new PaneStateControl("pages-write-error", messages, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("pages-notice", messages, PaneStateKind.Notice, notice, _noticeAction);

        // With a page or the new page form open, the state goes in the detail, which is all a narrow pane shows.
        var state = DetailOpen ? PaneRegion.Detail : PaneRegion.Main;
        if (_loadFailed)
        {
            yield return new PaneStateControl("pages-unavailable", state, PaneStateKind.Error,
                "Your pages are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_pages is not { } pages)
        {
            yield return new PaneStateControl("pages-loading", state, PaneStateKind.Loading, "Loading your pages…");
            yield break;
        }

        var landing = pages.FirstOrDefault(page => !page.IsHidden);
        yield return PaneControl.For<CustomPagesList, CustomPagesListData>("pages-list", PaneRegion.Main,
            new([.. pages.Select((page, index) => new CustomPagesListRow(page.Id, CustomPagePaneView.Glyph(page.IconId), page.Title,
                    Routes.Href(PagesPaneView.Page(page.Id)) ?? "", PageStatus(page, landing),
                    Bind(page, p => MoveAsync(p, index - 1)), Bind(page, p => MoveAsync(p, index + 1))))],
                SelectedId, Creating, AtLimit, _writing, Routes.Href(PagesPaneView.NewPage) ?? ""));

        foreach (var control in DetailControls(pages, landing))
            yield return control;
    }

    private IEnumerable<PaneControl> DetailControls(IReadOnlyList<CustomPage> pages, CustomPage? landing)
    {
        if (Creating)
        {
            if (AtLimit)
            {
                yield return new PaneStateControl("pages-limit", PaneRegion.Detail, PaneStateKind.Notice,
                    $"You have {IUserPages.MaxPages} pages, the most you can keep. Delete one to add another.", new("Back to pages", DetailBack));
                yield break;
            }
            yield return PaneControl.For<CustomPageForm, CustomPageFormControl>("pages-form", PaneRegion.Detail,
                new("pages-form", "New page", _name, _iconId, _styleId, _formError, _writing, "Create page",
                    Handle<string>(SetName), Handle<string>(SetIcon), Handle<string>(SetStyle), Handle(SaveAsync), DetailBack)
                {
                    Templates = Pages?.Templates ?? [],
                    TemplateId = _templateId,
                    TemplateChanged = Handle<string>(SetTemplate),
                });
            yield break;
        }
        if (SelectedId is null)
            yield break;
        if (Selected is not { } page)
        {
            yield return new PaneStateControl("pages-missing", PaneRegion.Detail, PaneStateKind.Notice,
                "This page doesn't exist. It may have been deleted.", new("Back to pages", DetailBack));
            yield break;
        }

        // The store keeps one page visible, so the last visible page can't be hidden or deleted.
        var lastVisible = !page.IsHidden && pages.Count(other => !other.IsHidden) == 1;
        var template = Template(page);
        var open = Routes.Href(CustomPagePaneView.Destination(page.Id)) ?? "";
        yield return PaneControl.For<CustomPageHeader, CustomPageHeaderData>("pages-detail-header", PaneRegion.Detail,
            new(CustomPagePaneView.Glyph(page.IconId), page.Title, PageStatus(page, landing), template?.Title, open));
        yield return PaneControl.For<CustomPageForm, CustomPageFormControl>("pages-form", PaneRegion.Detail,
            new("pages-form", "Title, icon and style", _name, _iconId, _styleId, _formError, _writing, "Save",
                Handle<string>(SetName), Handle<string>(SetIcon), Handle<string>(SetStyle), Handle(SaveAsync), default));
        yield return PaneControl.For<CustomPageVisibility, CustomPageVisibilityData>("pages-visibility", PaneRegion.Detail,
            new(page.Id, page.Title, !page.IsHidden, lastVisible, _writing, Bind(page, SetHiddenAsync)));
        yield return PaneControl.For<CustomPageDangerZone, CustomPageDangerData>("pages-danger", PaneRegion.Detail,
            new(page.Title, template?.Title, lastVisible, _writing, _confirm,
                Handle(() => ConfirmAsync(CustomPageConfirmation.Reset)), Handle(() => ConfirmAsync(CustomPageConfirmation.Delete)),
                _confirm == CustomPageConfirmation.Reset ? Bind(page, ResetAsync) : Bind(page, DeleteAsync),
                Handle(() => ConfirmAsync(CustomPageConfirmation.None))));
    }

    private static PaneStatus? PageStatus(CustomPage page, CustomPage? landing) =>
        page.IsHidden ? new("Hidden", StatusTone.Neutral) : page == landing ? new("Landing page", StatusTone.Success) : null;

    private Task SetName(string name)
    {
        _name = name;
        return Task.CompletedTask;
    }

    private Task SetIcon(string iconId)
    {
        _iconId = iconId;
        return Task.CompletedTask;
    }

    private Task SetStyle(string styleId)
    {
        _styleId = styleId;
        return Task.CompletedTask;
    }

    private PageTemplate? Template(CustomPage page) =>
        page.TemplateId is { } id ? Pages?.Templates.FirstOrDefault(template => template.Id == id) : null;

    // Choosing a template fills in its title, icon and style, keeping a title the owner already typed.
    private Task SetTemplate(string templateId)
    {
        var previous = Pages?.Templates.FirstOrDefault(template => template.Id == _templateId);
        var next = Pages?.Templates.FirstOrDefault(template => template.Id == templateId);
        _templateId = next?.Id ?? "";
        if (_name.Trim().Length == 0 || _name == previous?.Title)
            _name = next?.Title ?? "";
        _iconId = next?.IconId ?? PageIcons.All[0].Id;
        _styleId = next?.LayoutStyleId ?? PageLayoutStyles.Default.Id;
        return Task.CompletedTask;
    }

    private Task ConfirmAsync(CustomPageConfirmation confirmation)
    {
        _confirm = confirmation;
        if (confirmation != CustomPageConfirmation.None)
            ClearMessages();
        return Task.CompletedTask;
    }

    private void ClearMessages()
    {
        _formError = _writeError = _notice = null;
        _noticeAction = null;
    }

    private Task SaveAsync()
    {
        var name = _name.Trim();
        if (name.Length is 0 or > IUserPages.MaxTitleLength || name.Any(char.IsControl))
        {
            _formError = $"Enter a page title of 1 to {IUserPages.MaxTitleLength} characters.";
            return Task.CompletedTask;
        }

        if (!Creating)
            return Selected is { } editing ? WriteAsync(async pages =>
            {
                // The page's current order and visibility, in case it moved or was hidden while the form was open.
                await pages.UpdateAsync(editing.Id, name, _iconId, _styleId, editing.Order, editing.IsHidden, Lifetime);
                _notice = $"Saved {name}.";
                _draftFor = null;
            }) : Task.CompletedTask;

        return WriteAsync(async pages =>
        {
            var page = _templateId.Length > 0
                ? await pages.CreateFromTemplateAsync(_templateId, name, _iconId, _styleId, Lifetime)
                : await pages.CreateAsync(name, _iconId, _styleId, PageLayout.Empty, Lifetime);
            _notice = page.TemplateId is null ? $"Created {page.Title}. Open it to add blocks." : $"Created {page.Title}.";
            _noticeAction = new("Open page", default)
            {
                Href = Routes.Href(CustomPagePaneView.Destination(page.Id)), SameTab = true, AccessibleLabel = $"Open {page.Title}",
            };
            _keepMessages = true;
            await GoAsync(PagesPaneView.Page(page.Id));
        });
    }

    private Task MoveAsync(CustomPage page, int order) => WriteAsync(async pages =>
    {
        await pages.UpdateAsync(page.Id, page.Title, page.IconId, page.LayoutStyleId, order, page.IsHidden, Lifetime);
        _notice = $"Moved {page.Title} to position {order + 1}.";
    });

    private Task SetHiddenAsync(CustomPage page) => WriteAsync(async pages =>
    {
        await pages.UpdateAsync(page.Id, page.Title, page.IconId, page.LayoutStyleId, page.Order, !page.IsHidden, Lifetime);
        _notice = page.IsHidden ? $"{page.Title} is back in the menu." : $"{page.Title} is hidden from the menu. Its link still works.";
    });

    private Task DeleteAsync(CustomPage page) => WriteAsync(async pages =>
    {
        await pages.DeleteAsync(page.Id, Lifetime);
        _notice = $"Deleted {page.Title}.";
        _confirm = CustomPageConfirmation.None;
        _keepMessages = true;
        await GoAsync(PagesPaneView.Destination);
    });

    private Task ResetAsync(CustomPage page) => WriteAsync(async pages =>
    {
        await pages.ResetAsync(page.Id, Lifetime);
        _notice = $"Reset {page.Title} to its default.";
        _confirm = CustomPageConfirmation.None;
        _draftFor = null;
    });

    private async Task LoadAsync()
    {
        if (Pages is not { } pages)
            return;
        var version = ++_loadVersion;
        try
        {
            var list = await pages.ListAsync(Lifetime);
            if (Lifetime.IsCancellationRequested || version != _loadVersion) return;
            var recovered = _loadFailed || _pages is null;
            _pages = list;
            _loadFailed = false;
            SyncDraft();
            // A narrow pane that opened the selection while the list was unavailable shows it once the list loads.
            if (recovered && DetailOpen)
                ShowDetail();
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot load custom pages ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested && version == _loadVersion) _loadFailed = true;
        }
    }

    private async Task WriteAsync(Func<IUserPages, Task> write)
    {
        if (_writing || _loadFailed || Pages is not { } pages) return;
        _writing = true;
        ClearMessages();
        try
        {
            await write(pages);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ArgumentException ex) when (DetailOpen && ex is not ArgumentOutOfRangeException)
        {
            _formError = ex.Message.Split(" (Parameter", 2)[0];
        }
        catch (KeyNotFoundException)
        {
            _writeError = "That page no longer exists.";
            _confirm = CustomPageConfirmation.None;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            // The store's rules: the page cap and keeping one page visible. Another session may have changed the pages.
            _writeError = ex is InvalidOperationException ? ex.Message : "The pages changed. Try again.";
            _confirm = CustomPageConfirmation.None;
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            Logger.LogWarning("Cannot update custom pages ({FailureType}).", ex.GetType().Name);
            if (!Lifetime.IsCancellationRequested) _writeError = "Couldn't update your pages. Try again.";
        }
        finally
        {
            _writing = false;
        }
        if (!Lifetime.IsCancellationRequested) await LoadAsync();
    }

    private bool IsStoreFailure(Exception ex) => Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex);
}
