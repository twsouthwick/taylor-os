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
/// Lists the owner's pages in nav order, including hidden ones, and creates, edits, reorders, hides and deletes them.
/// A new page starts blank or from a registered template, and a template's page can be reset to its default.
/// Blocks are edited on each page. The store keeps at least one page visible, so the last visible page can't be hidden or
/// deleted; deleting the landing page makes the next visible page the landing page.
/// </summary>
public sealed class CustomPagesSettingsTab : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<CustomPagesSettingsTab> Logger { get; set; } = default!;
    [Inject] private PaneRoutes Routes { get; set; } = default!;

    private IReadOnlyList<CustomPage>? _pages;
    private int _loadVersion;
    private bool _loadFailed, _writing, _creating;
    private CustomPage? _editing, _deleting, _resetting;
    private string _name = "", _iconId = "", _styleId = "", _templateId = "";
    private string? _formError, _writeError, _notice;
    private PaneButton? _noticeAction;

    private IUserPages? Pages => User?.Features.Get<IUserPages>();
    private bool AtLimit => _pages?.Count >= IUserPages.MaxPages;

    protected override Task OnInitializedAsync()
    {
        Watch(IUserPages.Changed, LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        yield return new PaneTextControl("pages-help", PaneRegion.Intro,
            $"Your pages come first in the dashboard menu, in this order. Save up to {IUserPages.MaxPages} pages; edit each page's blocks on the page itself.");
        if (_writeError is { } error)
            yield return new PaneStateControl("pages-write-error", PaneRegion.Top, PaneStateKind.Error, error);
        if (_notice is { } notice)
            yield return new PaneStateControl("pages-notice", PaneRegion.Top, PaneStateKind.Notice, notice, _noticeAction);

        if (_loadFailed)
        {
            yield return new PaneStateControl("pages-unavailable", PaneRegion.Main, PaneStateKind.Error,
                "Your pages are temporarily unavailable.", new("Try again", Handle(LoadAsync)));
            yield break;
        }
        if (_pages is not { } pages)
        {
            yield return new PaneStateControl("pages-loading", PaneRegion.Main, PaneStateKind.Loading, "Loading your pages…");
            yield break;
        }

        if (_deleting is { } deleting)
        {
            yield return new PaneStateControl("pages-delete-confirm", PaneRegion.Main, PaneStateKind.Notice,
                $"Delete {deleting.Title}? Its layout is deleted too, and this can't be undone.",
                new("Delete page", Bind(deleting, DeleteAsync)) { Kind = PaneActionKind.Destructive, Disabled = _writing });
            yield return new PaneButtonControl("pages-delete-cancel", PaneRegion.Main,
                new("Keep page", Handle(CancelAsync)) { Disabled = _writing });
        }

        if (_resetting is { } resetting && Template(resetting) is { } template)
        {
            yield return new PaneStateControl("pages-reset-confirm", PaneRegion.Main, PaneStateKind.Notice,
                $"Reset {resetting.Title} to the {template.Title} default? Its title, icon, style and blocks go back to the template's.",
                new("Reset page", Bind(resetting, ResetAsync)) { Kind = PaneActionKind.Destructive, Disabled = _writing });
            yield return new PaneButtonControl("pages-reset-cancel", PaneRegion.Main,
                new("Keep changes", Handle(CancelAsync)) { Disabled = _writing });
        }

        if (_creating || _editing is not null)
        {
            var editing = _editing;
            yield return PaneControl.For<CustomPageForm, CustomPageFormControl>("pages-form", PaneRegion.Main,
                new("pages-form", editing is null ? "New page" : $"Edit {editing.Title}", _name, _iconId, _styleId, _formError, _writing,
                    editing is null ? "Create page" : "Save page", Handle<string>(SetName), Handle<string>(SetIcon), Handle<string>(SetStyle),
                    Handle(SaveAsync), Handle(CancelAsync))
                {
                    Templates = editing is null ? Pages?.Templates ?? [] : [],
                    TemplateId = _templateId,
                    TemplateChanged = Handle<string>(SetTemplate),
                });
        }

        var list = pages.Count == 0
            ? (PaneControl)new PaneStateControl("pages-empty", PaneRegion.Main, PaneStateKind.Empty,
                "You don't have any pages yet. Create one to add it to the dashboard menu.")
            : new PaneListControl("pages-list", PaneRegion.Main, $"Your pages ({pages.Count} of {IUserPages.MaxPages})", "pages-list-title",
                [.. pages.Select((page, index) => PageRow(page, index, pages))]);
        yield return list;

        if (AtLimit)
            yield return new PaneStateControl("pages-limit", PaneRegion.Main, PaneStateKind.Notice,
                $"You have {IUserPages.MaxPages} pages, the most you can keep. Delete one to add another.");
        else if (!_creating)
            yield return new PaneButtonControl("pages-new", PaneRegion.Main,
                new("New page", Handle(StartCreateAsync)) { Kind = PaneActionKind.Primary, Disabled = _writing });
    }

    private PaneListRow PageRow(CustomPage page, int index, IReadOnlyList<CustomPage> pages)
    {
        var icon = PageIcons.Find(page.IconId) ?? PageIcons.All[0];
        var style = PageLayoutStyles.Find(page.LayoutStyleId) ?? PageLayoutStyles.Default;
        // The store keeps one page visible, so the last visible page can't be hidden or deleted.
        var lastVisible = !page.IsHidden && pages.Count(other => !other.IsHidden) == 1;
        var busy = _writing || _deleting is not null || _resetting is not null;
        var template = Template(page);
        return new(page.Id, $"{icon.Glyph} {page.Title}",
            $"{style.DisplayName} style · {icon.DisplayName} icon" + (template is null ? "" : $" · From the {template.Title} template"),
            Status: page.IsHidden ? new("Hidden", StatusTone.Neutral)
                : pages.First(other => !other.IsHidden) == page ? new("Landing page", StatusTone.Success) : null,
            Actions:
            [
                new("Open", default) { Href = Routes.Href(CustomPagePaneView.Destination(page.Id)), SameTab = true, AccessibleLabel = $"Open {page.Title}" },
                new("Edit", Bind(page, StartEditAsync)) { AccessibleLabel = $"Edit {page.Title}'s title, icon and style", Disabled = busy },
                new("Move up", Bind(page, p => MoveAsync(p, index - 1)))
                    { AccessibleLabel = $"Move {page.Title} up", Disabled = busy || index == 0 },
                new("Move down", Bind(page, p => MoveAsync(p, index + 1)))
                    { AccessibleLabel = $"Move {page.Title} down", Disabled = busy || index == pages.Count - 1 },
                new(page.IsHidden ? "Show" : "Hide", Bind(page, SetHiddenAsync))
                {
                    AccessibleLabel = lastVisible ? $"Hide {page.Title} (keep at least one page visible)"
                        : page.IsHidden ? $"Show {page.Title} in the menu" : $"Hide {page.Title} from the menu",
                    Disabled = busy || lastVisible,
                },
                .. (template is null ? Array.Empty<PaneButton>() :
                [
                    new("Reset to default", Bind(page, StartResetAsync))
                    {
                        AccessibleLabel = $"Reset {page.Title} to the {template.Title} default", Disabled = busy,
                    },
                ]),
                new("Delete", Bind(page, StartDeleteAsync))
                {
                    Kind = PaneActionKind.Destructive,
                    AccessibleLabel = lastVisible ? $"Delete {page.Title} (keep at least one page visible)" : $"Delete {page.Title}",
                    Disabled = busy || lastVisible,
                },
            ]);
    }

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

    private Task StartCreateAsync()
    {
        _creating = true;
        _editing = _deleting = _resetting = null;
        _templateId = "";
        _name = "";
        _iconId = PageIcons.All[0].Id;
        _styleId = PageLayoutStyles.Default.Id;
        ClearMessages();
        return Task.CompletedTask;
    }

    private Task StartEditAsync(CustomPage page)
    {
        _editing = page;
        _creating = false;
        _deleting = _resetting = null;
        _name = page.Title;
        _iconId = page.IconId;
        _styleId = page.LayoutStyleId;
        ClearMessages();
        return Task.CompletedTask;
    }

    private Task StartDeleteAsync(CustomPage page)
    {
        _deleting = page;
        _creating = false;
        _editing = _resetting = null;
        ClearMessages();
        return Task.CompletedTask;
    }

    private Task StartResetAsync(CustomPage page)
    {
        _resetting = page;
        _creating = false;
        _editing = _deleting = null;
        ClearMessages();
        return Task.CompletedTask;
    }

    private Task CancelAsync()
    {
        _creating = false;
        _editing = _deleting = _resetting = null;
        _formError = null;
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

        if (_editing is { } editing)
            return WriteAsync(async pages =>
            {
                await pages.UpdateAsync(editing.Id, name, _iconId, _styleId, editing.Order, editing.IsHidden, Lifetime);
                _notice = $"Saved {name}.";
                _editing = null;
            });

        return WriteAsync(async pages =>
        {
            var page = _templateId.Length > 0
                ? await pages.CreateFromTemplateAsync(_templateId, name, _iconId, _styleId, Lifetime)
                : await pages.CreateAsync(name, _iconId, _styleId, PageLayout.Empty, Lifetime);
            _notice = page.TemplateId is null ? $"Created {page.Title}. Open it to add blocks." : $"Created {page.Title}.";
            _noticeAction = new("Open page", default) { Href = Routes.Href(CustomPagePaneView.Destination(page.Id)), SameTab = true };
            _creating = false;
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
        _deleting = null;
    });

    private Task ResetAsync(CustomPage page) => WriteAsync(async pages =>
    {
        await pages.ResetAsync(page.Id, Lifetime);
        _notice = $"Reset {page.Title} to its default.";
        _resetting = null;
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
            _pages = list;
            // Keep the open form on the page's current order and visibility; the draft title, icon and style stay as typed.
            _editing = _editing is { } editing ? list.FirstOrDefault(page => page.Id == editing.Id) : null;
            _deleting = _deleting is { } deleting ? list.FirstOrDefault(page => page.Id == deleting.Id) : null;
            _resetting = _resetting is { } resetting ? list.FirstOrDefault(page => page.Id == resetting.Id) : null;
            _loadFailed = false;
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
        _formError = _writeError = _notice = null;
        _noticeAction = null;
        try
        {
            await write(pages);
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested) { }
        catch (ArgumentException ex) when (_creating || _editing is not null)
        {
            _formError = ex.Message.Split(" (Parameter", 2)[0];
        }
        catch (KeyNotFoundException)
        {
            _writeError = "That page no longer exists.";
            _editing = _deleting = _resetting = null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
        {
            // The store's rules: the page cap and keeping one page visible. Another session may have changed the pages.
            _writeError = ex is InvalidOperationException ? ex.Message : "The pages changed. Try again.";
            _deleting = _resetting = null;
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
