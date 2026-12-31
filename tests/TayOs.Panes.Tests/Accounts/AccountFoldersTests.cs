using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Accounts;
using TayOs.Services;
using Xunit;

namespace TayOs.Panes.Tests.Accounts;

[Trait("Category", "Unit")]
public sealed class AccountFoldersTests
{
    [Fact]
    public async Task TheFoldersSectionStartsCollapsedWithoutLoadingFolders()
    {
        // Arrange
        var folders = new FakeFolders();
        await using var context = CreateContext(folders);

        // Act
        var tab = AccountsTabTests.Render(context);

        // Assert
        Assert.Single(tab.FindAll("[data-section=folders]"));
        Assert.True(tab.Find("[data-section=folders] .account-section__body").HasAttribute("hidden"));
        Assert.Equal("Inbox + 1 folder", Summary(tab));
        Assert.Empty(folders.ListedParents);
    }

    [Fact]
    public async Task ShowsSavedFoldersAndTheirParentsWithoutLoadingUnrelatedBranches()
    {
        // Arrange
        var folders = new FakeFolders();
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);

        // Act
        await OpenAsync(tab);

        // Assert
        Assert.Equal([null, "projects"], folders.ListedParents);
        Assert.Equal("mail folders", tab.Find("[role=tree]").GetAttribute("aria-label"));
        Assert.Equal("true", Row(tab, "Projects").GetAttribute("aria-expanded"));
        Assert.Equal("false", Row(tab, "Projects").GetAttribute("aria-checked"));
        Assert.Equal("true", Row(tab, "Builds").GetAttribute("aria-checked"));
        Assert.Equal("2", Row(tab, "Builds").GetAttribute("aria-level"));
        Assert.Equal("7", Row(tab, "Builds").QuerySelector(".pane-tree__count")?.TextContent);
    }

    [Fact]
    public async Task CollapsingAParentWithAWatchedFolderSaysItContainsCheckedItems()
    {
        // Arrange
        await using var context = CreateContext(new FakeFolders());
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        await Row(tab, "Projects").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Assert
        Assert.Empty(tab.FindAll("[aria-label=Builds]"));
        Assert.Contains("Contains checked items.", Row(tab, "Projects").GetAttribute("aria-description"));
    }

    [Fact]
    public async Task SearchingShowsMatchingFoldersUnderTheirParents()
    {
        // Arrange
        await using var context = CreateContext(new FakeFolders());
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);
        await Row(tab, "Projects").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Act
        await tab.Find("input[type=search]").InputAsync("build");

        // Assert
        Assert.Collection(tab.FindAll("[role=treeitem]"),
            row => Assert.Equal("Projects", row.GetAttribute("aria-label")),
            row => Assert.Equal("Builds", row.GetAttribute("aria-label")));
    }

    [Fact]
    public async Task AccountSectionsFormOneOrderedSetThatStartsCollapsed()
    {
        // Arrange
        await using var context = CreateSectionsContext();

        // Act
        var tab = AccountsTabTests.Render(context);

        // Assert
        Assert.Equal(["access", "calendars", "folders"], Sections(tab).Select(section => section.GetAttribute("data-section")));
        Assert.Equal(["Change access", "Calendars", "Folders"],
            Sections(tab).Select(section => section.QuerySelector(".account-section__title")?.TextContent));
        Assert.Equal(3, tab.FindAll(".account-card > .account-card__sections > .account-section").Count);
        Assert.Equal([false, false, false], Expanded(tab));
    }

    [Fact]
    public async Task AccountSectionsFormOneOrderedSetThatOpensIndependently()
    {
        // Arrange
        await using var context = CreateSectionsContext();
        var tab = AccountsTabTests.Render(context);
        await tab.Find("[data-section=calendars] .account-section__header").ClickAsync(new());
        var onlyCalendarsExpanded = Expanded(tab);
        await OpenAsync(tab);

        // Act
        var bothSectionsExpanded = Expanded(tab);
        await tab.Find("[data-section=calendars] .account-section__header").ClickAsync(new());

        // Assert
        Assert.Equal([false, true, false], onlyCalendarsExpanded);
        Assert.Equal([false, true, true], bothSectionsExpanded);
        Assert.Equal([false, false, true], Expanded(tab));
        Assert.Equal(["access", "calendars", "folders"], Sections(tab).Select(section => section.GetAttribute("data-section")));
        Assert.True(tab.Find("[data-section=calendars] .account-section__body").HasAttribute("hidden"));
        Assert.False(tab.Find("[data-section=folders] .account-section__body").HasAttribute("hidden"));
    }

    [Fact]
    public async Task InboxAndSpamAreShownAsDisabled()
    {
        // Arrange
        await using var context = CreateContext(new FakeFolders());
        var tab = AccountsTabTests.Render(context);

        // Act
        await OpenAsync(tab);

        // Assert
        Assert.Equal("true", Row(tab, "Inbox").GetAttribute("aria-checked"));
        Assert.Equal("true", Row(tab, "Inbox").GetAttribute("aria-disabled"));
        Assert.Contains("always watched", Row(tab, "Inbox").GetAttribute("aria-description"));
        Assert.Equal("true", Row(tab, "Spam").GetAttribute("aria-disabled"));
        Assert.Contains("Spam isn't synced.", Row(tab, "Spam").GetAttribute("aria-description"));
    }

    [Theory]
    [InlineData("Inbox")]
    [InlineData("Spam")]
    public async Task TogglingADisabledFolderSavesNothing(string label)
    {
        // Arrange
        var folders = new FakeFolders();
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        await ToggleAsync(tab, label);

        // Assert
        Assert.Empty(folders.Writes);
    }

    [Fact]
    public async Task OnlySavesTheToggledFolderAndKeepsInboxAndSpamDisabled()
    {
        // Arrange
        var folders = new FakeFolders();
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        await ToggleAsync(tab, "Projects");

        // Assert
        Assert.Equal([("personal", "projects", true)], folders.Writes);
        Assert.Equal("Inbox + 2 folders", Summary(tab));
        Assert.Equal("true", Row(tab, "Projects").GetAttribute("aria-checked"));
        Assert.Equal("false", Row(tab, "Alerts").GetAttribute("aria-checked"));
        Assert.Equal("true", Row(tab, "Inbox").GetAttribute("aria-disabled"));
        Assert.Equal("true", Row(tab, "Spam").GetAttribute("aria-disabled"));
    }

    [Fact]
    public async Task AFolderThatCanNoLongerBeFoundKeepsItsStateAndSaysSo()
    {
        // Arrange
        var folders = new FakeFolders { SaveResult = MailFolderWatchResult.FolderNotFound };
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        await ToggleAsync(tab, "Builds");

        // Assert
        Assert.Equal([("personal", "builds", false)], folders.Writes);
        Assert.Equal("true", Row(tab, "Builds").GetAttribute("aria-checked"));
        Assert.Contains("This folder is no longer available.", tab.Find("[data-section=folders]").TextContent);
    }

    [Theory]
    [InlineData(null, "Inbox only")]
    [InlineData("projects", "Inbox + 1 folder")]
    public async Task TogglingAgainAfterAFailedSaveStopsWatchingTheFolder(string? additionalWatchedId, string summary)
    {
        // Arrange
        var folders = new FakeFolders(additionalWatchedId: additionalWatchedId) { SaveResult = MailFolderWatchResult.FolderNotFound };
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);
        await ToggleAsync(tab, "Builds");
        folders.SaveResult = MailFolderWatchResult.Saved;

        // Act
        await ToggleAsync(tab, "Builds");

        // Assert
        Assert.Equal("false", Row(tab, "Builds").GetAttribute("aria-checked"));
        Assert.Equal(summary, Summary(tab));
    }

    [Fact]
    public async Task ShowsProgressWhileWaitingForChildren()
    {
        // Arrange
        var folders = new FakeFolders { Archive = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        var expand = Row(tab, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Assert
        tab.WaitForAssertion(() => Assert.Contains("Loading children", tab.Find(".pane-tree [role=status]").TextContent));
        folders.Archive.SetResult([]);
        await expand;
    }

    [Fact]
    public async Task LoadsChildrenOnExpand()
    {
        // Arrange
        var folders = new FakeFolders { Archive = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        folders.Archive.SetResult([new(new("receipts", "Receipts", "archive", false), false)]);
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        var listedBeforeExpansion = folders.ListedParents.ToArray();
        await Row(tab, "Archive").QuerySelector(".pane-tree__chevron")!.ClickAsync(new());

        // Assert
        Assert.DoesNotContain("archive", listedBeforeExpansion);
        tab.WaitForAssertion(() => Assert.Equal("2", Row(tab, "Receipts").GetAttribute("aria-level")));
        Assert.Equal([null, "projects", "archive"], folders.ListedParents);
    }

    [Fact]
    public async Task AWatchedFolderTheProviderNoLongerListsIsCountedButNotInTheTree()
    {
        // Arrange
        await using var context = CreateContext(new FakeFolders("deleted"));
        var tab = AccountsTabTests.Render(context);

        // Act
        await OpenAsync(tab);

        // Assert
        Assert.Equal("Inbox + 1 folder", Summary(tab));
        Assert.Empty(tab.FindAll("[role=treeitem][aria-label=deleted]"));
        Assert.Single(tab.FindAll("[data-section=folders] button"), button => button.TextContent == "Stop watching deleted");
    }

    [Fact]
    public async Task CanStopWatchingAFolderThatTheProviderNoLongerLists()
    {
        // Arrange
        var folders = new FakeFolders("deleted");
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);
        var remove = tab.FindAll("[data-section=folders] button").Single(button => button.TextContent == "Stop watching deleted");

        // Act
        await remove.ClickAsync(new());

        // Assert
        Assert.Equal([("personal", "deleted", false)], folders.Writes);
        Assert.Equal("Inbox only", Summary(tab));
        Assert.DoesNotContain("Stop watching deleted", tab.Markup);
    }

    [Fact]
    public async Task ColdPickerUsesOneSnapshotToRevealWatches()
    {
        // Arrange
        var folders = SnapshotFolders();
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);

        // Act
        await OpenAsync(tab);

        // Assert
        Assert.Equal("true", Row(tab, "Builds").GetAttribute("aria-checked"));
        Assert.Equal("false", Row(tab, "Archive").GetAttribute("aria-expanded"));
        Assert.Equal(1, folders.SnapshotReads);
        Assert.Empty(folders.ListedParents);
    }

    [Fact]
    public async Task ColdPickerUsesOneSnapshotToRevealWatchesAndFilterUnopenedBranches()
    {
        // Arrange
        var folders = SnapshotFolders();
        await using var context = CreateContext(folders);
        var tab = AccountsTabTests.Render(context);
        await OpenAsync(tab);

        // Act
        await tab.Find("input[type=search]").InputAsync("receipts");

        // Assert
        Assert.Equal("2", Row(tab, "Receipts").GetAttribute("aria-level"));
        Assert.Equal(1, folders.SnapshotReads);
        Assert.Empty(folders.ListedParents);
    }

    private static FakeFolders SnapshotFolders() => new()
    {
        Snapshot = [
            new("inbox", "Inbox", null, false, IsInbox: true),
            new("projects", "Projects", null, true),
            new("builds", "Builds", "projects", false),
            new("archive", "Archive", null, true),
            new("receipts", "Receipts", "archive", false)
        ]
    };

    private static BunitContext CreateSectionsContext()
    {
        var folders = new FakeFolders();
        var context = AccountsTabTests.CreateContext(new AccountsTabTests.FakeAccounts([], [
            new("personal", "Personal mail", "Outlook", "/fake/reconnect/personal", "/fake/remove/personal",
                MailAccountAccess.Read | CalendarAccountAccess.Read, AccountsTabTests.Outlook)
        ]));
        context.Services.AddSingleton<IMailFolderSelection>(folders);
        context.Services.AddSingleton<IAccountFolderTree>(folders);
        context.Services.AddSingleton<ICalendarPaneSource>(new AccountsTabTests.FakeCalendars(
            [new CalendarAccount("personal", "Personal mail", null, [], null)]));
        return context;
    }

    private static BunitContext CreateContext(FakeFolders folders)
    {
        var context = AccountsTabTests.CreateContext(new AccountsTabTests.FakeAccounts([], [
            new("personal", "Personal mail", "Gmail", null, "/remove/personal", MailAccountAccess.Read),
            new("work", "Work calendar", "Outlook", null, "/remove/work", CalendarAccountAccess.Read)
        ]));
        context.Services.AddSingleton<IMailFolderSelection>(folders);
        context.Services.AddSingleton<IAccountFolderTree>(folders);
        return context;
    }

    private static IReadOnlyList<IElement> Sections(IRenderedComponent<AccountsTab> tab) => tab.FindAll(".account-section");

    private static bool[] Expanded(IRenderedComponent<AccountsTab> tab) =>
        [.. Sections(tab).Select(section => section.QuerySelector(".account-section__header")?.GetAttribute("aria-expanded") == "true")];

    private static string Summary(IRenderedComponent<AccountsTab> tab) =>
        tab.Find("[data-section=folders] .account-section__summary").TextContent;

    private static IElement Row(IRenderedComponent<AccountsTab> tab, string label) =>
        tab.Find($"[role=treeitem][aria-label='{label}']");

    private static Task OpenAsync(IRenderedComponent<AccountsTab> tab) =>
        tab.Find("[data-section=folders] .account-section__header").ClickAsync(new());

    private static Task ToggleAsync(IRenderedComponent<AccountsTab> tab, string label) =>
        Row(tab, label).QuerySelector(".pane-tree__check")!.ClickAsync(new());

    private sealed class FakeFolders(string watchedId = "builds", string? additionalWatchedId = null) : IMailFolderSelection, IAccountFolderTree
    {
        private readonly HashSet<string> _watched = additionalWatchedId is null ? [watchedId] : [watchedId, additionalWatchedId];
        public List<string?> ListedParents { get; } = [];
        public List<(string Alias, string Id, bool Watched)> Writes { get; } = [];
        public TaskCompletionSource<IReadOnlyList<MailFolderEntry>>? Archive { get; init; }
        public IReadOnlyList<MailFolder>? Snapshot { get; init; }
        public int SnapshotReads { get; private set; }
        public MailFolderWatchResult SaveResult { get; set; } = MailFolderWatchResult.Saved;

        public async Task<IReadOnlyList<MailFolderEntry>?> ListAsync(string alias, string? parentId, CancellationToken ct)
        {
            Assert.Equal("personal", alias);
            ListedParents.Add(parentId);
            return parentId switch
            {
                null => [Entry(new("inbox", "Inbox", null, false, IsInbox: true)),
                    Entry(new("projects", "Projects", null, true)),
                    Entry(new("archive", "Archive", null, true)),
                    Entry(new("spam", "Spam", null, false, CannotWatchReason: "Spam isn't synced."))],
                "projects" => [Entry(new("builds", "Builds", parentId, false, UnreadCount: 7)),
                    Entry(new("alerts", "Alerts", parentId, false))],
                "archive" when Archive is { } pending => await pending.Task.WaitAsync(ct),
                _ => throw new InvalidOperationException($"Unexpected parent: {parentId}")
            };
        }

        public Task<IReadOnlyList<WatchedMailFolder>> GetWatchedAsync(string alias, CancellationToken ct)
        {
            Assert.Equal("personal", alias);
            return Task.FromResult<IReadOnlyList<WatchedMailFolder>>(
                [.. _watched.Select(id => new WatchedMailFolder(id, id, default, null, null))]);
        }

        public Task<MailFolderWatchResult> SetWatchedAsync(string alias, string folderId, bool watched, CancellationToken ct)
        {
            Writes.Add((alias, folderId, watched));
            if (SaveResult == MailFolderWatchResult.Saved)
            {
                if (watched) _watched.Add(folderId);
                else _watched.Remove(folderId);
            }
            return Task.FromResult(SaveResult);
        }

        public Task<IReadOnlyList<MailFolder>?> ListSnapshotAsync(string alias, CancellationToken ct)
        {
            SnapshotReads++;
            return Task.FromResult(Snapshot);
        }

        public Task<IReadOnlySet<string>> FindAncestorsAsync(string alias, IReadOnlySet<string> watched, IReadOnlySet<string> roots,
            CancellationToken ct)
        {
            Assert.Null(Snapshot);
            return Task.FromResult<IReadOnlySet<string>>(watched.Contains("builds") ? new HashSet<string> { "projects" } : new HashSet<string>());
        }

        private MailFolderEntry Entry(MailFolder folder) => new(folder, folder.IsInbox || _watched.Contains(folder.Id));
    }
}
