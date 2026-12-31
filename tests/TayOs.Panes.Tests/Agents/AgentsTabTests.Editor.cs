using Bunit;
using NSubstitute;
using TayOs.Components.Panes.Agents;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Agents;

public sealed partial class AgentsTabTests
{
    private static readonly PrivateAgentToolChoice FeedTool =
        new("plugin.feed", "Feed reader", "Read one feed.", "Public feed", [new("feed-1", "Morning feed"), new("feed-2", "Evening feed")], false, null);

    private static readonly PrivateAgentToolChoice NotesTool =
        new("plugin.notes", "Notes reader", "Read saved notes.", "Plugin source", [], true, null);

    [Fact]
    public async Task NewAgentStacksInstructionsAboveToolsAndFocusesTheName()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;

        // Act
        Button(Editor(tab), "New agent").Click();

        // Assert
        AssertFocused(ui, tab.Find("input[maxlength='160']"));
        var rows = tab.FindAll(".agent-editor-row h4").Select(heading => heading.TextContent).ToArray();
        Assert.Equal(["Instructions", "Tools & sources"], rows);
        Assert.Contains("What should this agent do?", tab.Find(".agent-editor-row").TextContent);
        Assert.Contains("Don't include credentials or secrets", tab.Find(".agent-editor-row").TextContent);
        Assert.Contains("this agent has no direct access to your connected sources", tab.Find("[data-state='no-agent-tools']").TextContent);
        Assert.Equal("No sources selected. Saving doesn't start a run.", Summary(tab));
        Assert.True(Button(Editor(tab), "Add tool").HasAttribute("disabled"));
        Assert.Equal(["", "plugin.feed", "plugin.notes"], PickerOptions(tab));
    }

    [Fact]
    public async Task ChoosingAToolInThePickerEnablesAddTool()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        Button(Editor(tab), "New agent").Click();

        // Act
        tab.Find(".agent-tool-picker select").Change("plugin.feed");

        // Assert
        Assert.False(Button(Editor(tab), "Add tool").HasAttribute("disabled"));
    }

    [Fact]
    public async Task NewAgentAddsToolsFromThePicker()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        Button(Editor(tab), "New agent").Click();
        tab.Find(".agent-tool-picker select").Change("plugin.feed");

        // Act
        Button(Editor(tab), "Add tool").Click();

        // Assert
        var tool = tab.Find("[data-tool-id='plugin.feed']");
        Assert.Equal("Feed reader", tool.QuerySelector("legend")!.TextContent);
        Assert.Contains("Read one feed.", tool.TextContent);
        Assert.Contains("Require a source to run", tool.TextContent);
        AssertFocused(ui, tool.QuerySelector("select")!);
        Assert.Equal(["", "plugin.notes"], PickerOptions(tab));
        Assert.True(Button(Editor(tab), "Add tool").HasAttribute("disabled"));
    }

    [Fact]
    public async Task ChoosingAToolSourceCountsItInTheSummary()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        Button(Editor(tab), "New agent").Click();
        tab.Find(".agent-tool-picker select").Change("plugin.feed");
        Button(Editor(tab), "Add tool").Click();

        // Act
        tab.Find("[data-tool-id='plugin.feed'] select").Change("feed-2");

        // Assert
        Assert.Equal("1 source selected. Saving doesn't start a run.", Summary(tab));
    }

    [Fact]
    public async Task SavingANewAgentSavesTheDraftAndClosesTheEditor()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        Button(Editor(tab), "New agent").Click();
        tab.Find(".agent-tool-picker select").Change("plugin.feed");
        Button(Editor(tab), "Add tool").Click();
        tab.Find("[data-tool-id='plugin.feed'] select").Change("feed-2");
        tab.Find("input[maxlength='160']").Change("Evening brief");
        tab.Find("textarea").Change("Summarize the evening feed.");

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Id == null && draft.Title == "Evening brief"
            && draft.Instructions == "Summarize the evening feed." && !draft.CardOutput
            && draft.Tools.Single() == new PrivateAgentToolDraft("plugin.feed", false, "feed-2")), Arg.Any<CancellationToken>());
        tab.WaitForAssertion(() => Assert.Empty(tab.FindAll(".agent-editor")));
        Assert.Contains("Agent saved.", tab.Find("[data-state='private-notice']").TextContent);
    }

    [Fact]
    public async Task EditLoadsTheSavedRevision()
    {
        // Arrange
        var saved = new PrivateAgentDraft(Guid.NewGuid(), 3, "Brief", "Summarize.", [new("plugin.feed", true, "feed-1")]);
        var (ui, tab, _) = await EditorAsync([new(saved, false, [])], [FeedTool, NotesTool]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();

        // Act
        Button(Editor(tab), "Edit").Click();

        // Assert
        Assert.Equal("Edit revision 3", tab.Find(".agent-editor legend").TextContent);
        Assert.Equal("Brief", tab.Find("input[maxlength='160']").GetAttribute("value"));
        Assert.Equal("feed-1", tab.Find("[data-tool-id='plugin.feed'] select").GetAttribute("value"));
        Assert.True(tab.Find("[data-tool-id='plugin.feed'] input[type=checkbox]").HasAttribute("checked"));
    }

    [Fact]
    public async Task EditRoundTripsTheSavedRevisionAndCardOutput()
    {
        // Arrange
        var id = Guid.NewGuid();
        var saved = new PrivateAgentDraft(id, 3, "Brief", "Summarize.", [new("plugin.feed", true, "feed-1")]);
        var (ui, tab, agents) = await EditorAsync([new(saved, false, [])], [FeedTool, NotesTool]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(Editor(tab), "Edit").Click();
        tab.FindAll("label.agent-choice").Single(label => label.TextContent.Contains("Show the result as a card"))
            .QuerySelector("input")!.Change(true);

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Id == id && draft.Revision == 3
            && draft.Title == "Brief" && draft.CardOutput && draft.Tools.Single() == saved.Tools[0]), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EditingAnAgentExplainsUninstalledToolsAndUnavailableSources()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([new(RetiredToolDraft(), false, [])], [FeedTool]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();

        // Act
        Button(Editor(tab), "Edit").Click();

        // Assert
        Assert.Contains("no longer installed", tab.Find("[data-tool-id='plugin.retired']").TextContent);
        Assert.Contains("Choose another source or remove this tool", tab.Find("[data-state='source-unavailable']").TextContent);
        Assert.Contains("Saved source unavailable", tab.Find("[data-tool-id='plugin.feed'] select").TextContent);
    }

    [Fact]
    public async Task SavingWithAnUninstalledToolIsRefused()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([new(RetiredToolDraft(), false, [])], [FeedTool]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(Editor(tab), "Edit").Click();

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        Assert.Contains("plugin.retired is no longer installed", tab.Find("[role=alert]").TextContent);
        await agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemovingAnUninstalledToolClearsItsErrorAndFocusesTheHeadingWhenNothingIsLeftToAdd()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([new(RetiredToolDraft(), false, [])], [FeedTool]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(Editor(tab), "Edit").Click();
        var heading = RefId(tab.Find("#agent-editor-tools"));
        Button(Editor(tab), "Save agent").Click();

        // Act
        Button(Editor(tab), "Remove plugin.retired").Click();

        // Assert
        Assert.Empty(tab.FindAll("[role=alert]"));
        // Nothing is left to add, so focus moves to the section heading rather than the disabled picker.
        AssertFocused(ui, heading);
    }

    [Fact]
    public async Task RemovingToolsReturnsFocusToThePickerAndOffersThemAgain()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([new(RetiredToolDraft(), false, [])], [FeedTool]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(Editor(tab), "Edit").Click();
        var picker = RefId(tab.Find(".agent-tool-picker select"));
        Button(Editor(tab), "Remove plugin.retired").Click();

        // Act
        tab.Find("[data-tool-id='plugin.feed'] button[aria-label='Remove Feed reader']").Click();

        // Assert
        Assert.Empty(tab.FindAll("[data-tool-id]"));
        AssertFocused(ui, picker);
        Assert.Equal(["", "plugin.feed"], PickerOptions(tab));
    }

    [Fact]
    public async Task DuplicateKeepsTheRevokedSourceWarning()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([new(RevokedFeedDraft(), false, ["plugin.feed"])], [LongFeedTool()]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();

        // Act
        Button(Editor(tab), "Duplicate").Click();

        // Assert
        Assert.Equal("New agent", tab.Find(".agent-editor legend").TextContent);
        Assert.Single(tab.FindAll("[data-state='source-unavailable']"));
    }

    [Fact]
    public async Task ChoosingAnotherSourceClearsTheRevokedSourceWarning()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([new(RevokedFeedDraft(), false, ["plugin.feed"])], [LongFeedTool()]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(Editor(tab), "Duplicate").Click();

        // Act
        tab.Find("[data-tool-id='plugin.feed'] select").Change(LongPickerValue);

        // Assert
        Assert.Empty(tab.FindAll("[data-state='source-unavailable']"));
    }

    [Fact]
    public async Task DuplicateSavesALongPickerValue()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([new(RevokedFeedDraft(), false, ["plugin.feed"])], [LongFeedTool()]);
        await using var _ = ui;
        tab.Find("ul[aria-label='Agent definitions'] button").Click();
        Button(Editor(tab), "Duplicate").Click();
        tab.Find("[data-tool-id='plugin.feed'] select").Change(LongPickerValue);

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Id == null
            && draft.Tools.Single().Source == LongPickerValue), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaveIsRefusedUntilRequiredFieldsAndSourcesAreFilled()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        var (titleRef, _) = StartNotesDraft(tab);

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        await agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
        var alert = tab.Find("[role=alert]");
        Assert.Contains("Enter an agent name.", alert.TextContent);
        Assert.Contains("Describe what this agent should do.", alert.TextContent);
        Assert.Contains("Choose a source for Notes reader", alert.TextContent);
        var title = tab.Find("input[maxlength='160']");
        Assert.Equal("true", title.GetAttribute("aria-invalid"));
        Assert.Equal("Enter an agent name.", tab.Find($"#{title.GetAttribute("aria-describedby")}").TextContent);
        AssertFocused(ui, titleRef);
    }

    [Fact]
    public async Task ErrorsUpdateAsTheOwnerFixesEachField()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        StartNotesDraft(tab);
        Button(Editor(tab), "Save agent").Click();
        tab.Find("textarea").Change("Summarize notes.");

        // Act
        tab.Find("input[maxlength='160']").Change("Notes");

        // Assert
        Assert.Null(tab.Find("input[maxlength='160']").GetAttribute("aria-invalid"));
        Assert.Equal("true", tab.Find("[data-tool-id='plugin.notes'] input[maxlength='512']").GetAttribute("aria-invalid"));
    }

    [Fact]
    public async Task SavingAgainFocusesTheFirstFieldThatIsStillInvalid()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        var (_, source) = StartNotesDraft(tab);
        Button(Editor(tab), "Save agent").Click();
        tab.Find("input[maxlength='160']").Change("Notes");
        tab.Find("textarea").Change("Summarize notes.");

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        AssertFocused(ui, source);
        await agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FillingTheLastMissingFieldClearsTheErrors()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        StartNotesDraft(tab);
        Button(Editor(tab), "Save agent").Click();
        tab.Find("input[maxlength='160']").Change("Notes");
        tab.Find("textarea").Change("Summarize notes.");
        Button(Editor(tab), "Save agent").Click();

        // Act
        tab.Find("[data-tool-id='plugin.notes'] input[maxlength='512']").Change("notes-key");

        // Assert
        Assert.Empty(tab.FindAll("[role=alert]"));
    }

    [Fact]
    public async Task SaveSucceedsOnceRequiredFieldsAndSourcesAreFilled()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([], [FeedTool, NotesTool]);
        await using var _ = ui;
        StartNotesDraft(tab);
        Button(Editor(tab), "Save agent").Click();
        tab.Find("input[maxlength='160']").Change("Notes");
        tab.Find("textarea").Change("Summarize notes.");
        Button(Editor(tab), "Save agent").Click();
        tab.Find("[data-tool-id='plugin.notes'] input[maxlength='512']").Change("notes-key");

        // Act
        Button(Editor(tab), "Save agent").Click();

        // Assert
        await agents.Received(1).SaveAsync(Arg.Is<PrivateAgentDraft>(draft => draft.Title == "Notes"
            && draft.Tools.Single() == new PrivateAgentToolDraft("plugin.notes", true, "notes-key")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelClosesTheEditorWithoutSaving()
    {
        // Arrange
        var (ui, tab, agents) = await EditorAsync([], [FeedTool]);
        await using var _ = ui;
        Button(Editor(tab), "New agent").Click();
        tab.Find("input[maxlength='160']").Change("Discarded");
        Button(Editor(tab), "Save agent").Click();

        // Act
        Button(Editor(tab), "Cancel").Click();

        // Assert
        Assert.Empty(tab.FindAll(".agent-editor"));
        await agents.DidNotReceive().SaveAsync(Arg.Any<PrivateAgentDraft>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelDiscardsTheDraft()
    {
        // Arrange
        var (ui, tab, _) = await EditorAsync([], [FeedTool]);
        await using var _ = ui;
        Button(Editor(tab), "New agent").Click();
        tab.Find("input[maxlength='160']").Change("Discarded");
        Button(Editor(tab), "Save agent").Click();
        Button(Editor(tab), "Cancel").Click();

        // Act
        Button(Editor(tab), "New agent").Click();

        // Assert
        Assert.Equal("", tab.Find("input[maxlength='160']").GetAttribute("value"));
        Assert.Empty(tab.FindAll("[role=alert]"));
    }

    private static readonly string LongPickerValue = "{\"alias\":\"" + new string('a', 600) + "\"}";

    private static PrivateAgentToolChoice LongFeedTool() =>
        FeedTool with { Options = [.. FeedTool.Options, new(LongPickerValue, "Long calendar")] };

    private static PrivateAgentDraft RevokedFeedDraft() =>
        new(Guid.NewGuid(), 1, "Brief", "Summarize.", [new("plugin.feed", false, "feed-1")]);

    private static PrivateAgentDraft RetiredToolDraft() =>
        new(Guid.NewGuid(), 1, "Brief", "Summarize.", [new("plugin.feed", false, "feed-gone"), new("plugin.retired", false, null)]);

    // Opens a new agent with a blank name and a Notes reader that requires a source, and returns the
    // name and source reference IDs from the renders that created them.
    private static (string Title, string Source) StartNotesDraft(IRenderedComponent<AgentsTab> tab)
    {
        Button(Editor(tab), "New agent").Click();
        var title = RefId(tab.Find("input[maxlength='160']"));
        tab.Find("input[maxlength='160']").Change("   ");
        tab.Find(".agent-tool-picker select").Change("plugin.notes");
        Button(Editor(tab), "Add tool").Click();
        var source = RefId(tab.Find("[data-tool-id='plugin.notes'] input[maxlength='512']"));
        tab.Find("[data-tool-id='plugin.notes'] input[type=checkbox]").Change(true);
        return (title, source);
    }

    private static Task<(BunitContext Ui, IRenderedComponent<AgentsTab> Tab, IPrivateAgents Agents)> EditorAsync(
        IReadOnlyList<PrivateAgentCard> cards, IReadOnlyList<PrivateAgentToolChoice> tools)
    {
        var owner = Guid.NewGuid();
        var history = Substitute.For<IAgentRunHistory>();
        history.ListAsync(null, Arg.Any<CancellationToken>()).Returns(new AgentRunPage([], null));
        var agents = Substitute.For<IPrivateAgents>();
        agents.LoadAsync(Arg.Any<CancellationToken>()).Returns(_ => new PrivateAgentsPage(cards, tools, null));
        var ui = CreateContext(history, owner, out _, agents: agents);
        var tab = Render(ui, owner);
        Show(tab, "My agents");
        return Task.FromResult((ui, tab, agents));
    }

    private static AngleSharp.Dom.IElement Editor(IRenderedComponent<AgentsTab> tab) => tab.Find("section[aria-label='My agents']");

    private static string Summary(IRenderedComponent<AgentsTab> tab) =>
        string.Join(' ', tab.Find("[data-state='agent-editor-summary']").TextContent.Split((char[])[' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries));

    private static string[] PickerOptions(IRenderedComponent<AgentsTab> tab) =>
        [.. tab.FindAll(".agent-tool-picker option").Select(option => option.GetAttribute("value") ?? "")];

    // bUnit only writes an element's reference ID in the render that creates the element.
    private static string RefId(AngleSharp.Dom.IElement element) => element.GetAttribute("blazor:elementReference")!;

    private static void AssertFocused(BunitContext ui, string reference) => Assert.Equal(reference,
        ((Microsoft.AspNetCore.Components.ElementReference)ui.JSInterop.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0]!).Id);

    private static void AssertFocused(BunitContext ui, AngleSharp.Dom.IElement element) =>
        ui.JSInterop.Invocations["Blazor._internal.domWrapper.focus"][^1].Arguments[0].ShouldBeElementReferenceTo(element);
}
