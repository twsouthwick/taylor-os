using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Agents;
using TayOs.Data;
using TayOs.Models;
using TayOs.News;
using TayOs.Services;
using TayOs.Services.Agents;
using TayOs.Testing.Fakes;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

[Collection(AppHostCollection.Name)]
public sealed class AgentModuleCompositionTests(PostgresFixture postgres)
{
    private const string Mail = "tayos.mail";
    private const string News = "tayos.news";
    private const string Calendar = "tayos.calendar";
    private const string SelectedCalendar = """{"AccountAlias":"calendar","CalendarId":"selected"}""";
    private const string BriefingId = "tayos.daily-briefing";
    private const string RegularId = "test.module-reads";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly (string Id, string Label, string Title, string Link)[] Sources =
    [
        (Mail, "Mail", "Synthetic mail", "https://mail.google.com/mail/#all/mail-1"),
        (News, "News", "Synthetic news", "https://news.example.test/story"),
        (Calendar, "Calendar", "Synthetic event", "https://calendar.google.com/calendar/event?eid=event-1")
    ];

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(null)]
    [InlineData(Mail)]
    [InlineData(Calendar)]
    public async Task TheBriefingCatalogListsInstalledSourcesWithoutReadingCalendarContents(string? omitted)
    {
        // Arrange
        var inputs = new CompositionInputs();
        await using var host = OpenUnitHost(inputs, omitted);
        var user = await host.OpenUserAsync();

        // Act
        var page = await user.Agents.BuiltIn.LoadAsync(default);

        // Assert
        Assert.DoesNotContain(inputs.Agenda.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ICalendarAgenda.ReadIncludedCalendarAsync));
        var briefing = Assert.Single(page.Agents, agent => agent.Id == BriefingId);
        Assert.Equal(("1", "Daily Briefing"), (briefing.Version, briefing.Title));
        Assert.Equal(Sources.Select(source => source.Label), briefing.Sources.Select(source => source.Label));
        foreach (var source in briefing.Sources.Where(source => source.Id == omitted || source.Id == News))
        {
            Assert.Empty(source.Options);
            Assert.NotNull(source.EmptyHint);
        }
        if (omitted != Mail)
        {
            var mailOptions = briefing.Sources.Single(source => source.Id == Mail).Options;
            Assert.Equal("inbox", Assert.Single(mailOptions, option => !option.Disabled).Value);
            Assert.Contains(mailOptions, option => option is { Value: "unreadable", Label: "Unshared (no read mail access)", Disabled: true });
        }
        if (omitted != Calendar)
        {
            Assert.Equal(SelectedCalendar, briefing.Sources.Single(source => source.Id == Calendar).Options[0].Value);
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(Mail)]
    [InlineData(News)]
    [InlineData(Calendar)]
    [InlineData("version")]
    [InlineData("consent")]
    public async Task TheBriefingRejectsUnavailableSourcesOrVersionsAndRequiresConsent(string guard)
    {
        // Arrange
        var omitted = guard is Mail or News or Calendar ? guard : null;
        await using var host = OpenUnitHost(new CompositionInputs(), omitted);
        var user = await host.OpenUserAsync();
        var selected = omitted is not null ? new Dictionary<string, string> { [omitted] = "not-installed" }
            : Selections(Guid.Empty, News);

        // Act
        var start = await user.Agents.BuiltIn.StartAsync(BriefingId, guard == "version" ? "unavailable" : "1",
            selected, guard != "consent", default);

        // Assert
        Assert.Null(start.RunId);
        Assert.Contains(guard switch
        {
            "version" => "version is no longer available",
            "consent" => "Confirm what can be sent",
            _ => "A selected tool is missing"
        }, start.Error);
    }

    [PostgresFact]
    public async Task CalendarSelectionMustStillBeApprovedWhenTheBriefingJobIsAdmitted()
    {
        // Arrange
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        await using var composition = await OpenPersistedAsync(database, omitted: null);
        var page = await composition.Agents.BuiltIn.LoadAsync(default);
        var briefing = page.Agents.First(agent => agent.Id == BriefingId);
        var selected = Selections(composition.Feed, omitted: null);
        selected[Calendar] = briefing.Sources.First(source => source.Id == Calendar).Options[1].Value;

        // Act
        var start = await composition.Agents.BuiltIn.StartAsync(BriefingId, "1", selected, true, default);
        var history = await composition.Agents.History.ListAsync(null, default);

        // Assert
        Assert.Null(start.RunId);
        Assert.Empty(history.Runs);
    }

    [PostgresTheory]
    [InlineData(null)]
    [InlineData(Mail)]
    [InlineData(News)]
    [InlineData(Calendar)]
    [InlineData("partial")]
    [InlineData("empty")]
    public async Task TheBriefingPersistsAttributionAndSummarizesOnlyAvailableSelectedRecords(string? variant)
    {
        // Arrange
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        var omitted = variant is Mail or News or Calendar ? variant : null;
        await using var composition = await OpenPersistedAsync(database, omitted);
        var selected = Selections(composition.Feed, omitted);
        if (variant is "partial" or "empty")
        {
            composition.Inputs.MailContent.ReadMessagesAsync("inbox", 5, Arg.Any<CancellationToken>()).Returns([]);
            selected.Remove(Calendar);
            if (variant == "empty")
                selected.Remove(News);
        }
        var installed = Sources.Where(source => source.Id != omitted).ToArray();
        var page = await composition.Agents.BuiltIn.LoadAsync(default);

        // Act
        var run = await composition.RunAsync(BriefingId, selected);

        // Assert
        if (omitted != News)
        {
            var briefing = Assert.Single(page.Agents, agent => agent.Id == BriefingId);
            Assert.Equal(composition.Feed.ToString(), Assert.Single(briefing.Sources.Single(source => source.Id == News).Options).Value);
        }
        var result = AssertCompleted(run, variant == "empty" ? "No records were available to summarize." : "Synthetic result.");
        if (variant == "empty")
        {
            Assert.Empty(result.Sources);
            Assert.Empty(composition.Inputs.Chat.Prompts);
        }
        else if (variant == "partial")
        {
            Assert.Contains("Mail: Available, but no matching records.", result.SourceStatuses);
            Assert.Contains("Calendar: Unavailable to this run (no source selected).", result.SourceStatuses);
            Assert.Equal(Sources[1].Link, Assert.Single(result.Sources).Url);
            Assert.Single(composition.Inputs.Chat.Prompts);
        }
        else
        {
            Assert.Equal(installed.Select(source => source.Link), result.Sources.Select(source => source.SafeLink()?.AbsoluteUri));
            Assert.Equal(3, result.SourceStatuses.Count);
            var prompt = Assert.Single(composition.Inputs.Chat.Prompts);
            Assert.Contains("untrusted data", prompt);
            foreach (var source in Sources)
                Assert.Equal(source.Id != omitted, prompt.Contains(source.Title, StringComparison.Ordinal));
            Assert.DoesNotContain("https://", prompt);
            Assert.Empty(composition.Inputs.Chat.Reads);
        }
    }

    [PostgresTheory]
    [InlineData(null)]
    [InlineData(Mail)]
    [InlineData(News)]
    [InlineData(Calendar)]
    public async Task ARegularAgentPersistsOnlyTheSourcesReadByItsInstalledTools(string? omitted)
    {
        // Arrange
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        await using var composition = await OpenPersistedAsync(database, omitted);
        var selected = Selections(composition.Feed, omitted);
        var installed = Sources.Where(source => source.Id != omitted).ToArray();

        // Act
        var run = await composition.RunAsync(RegularId, selected);

        // Assert
        var regular = AssertCompleted(run);
        var reads = composition.Inputs.Chat.Reads;
        Assert.Equal(installed.Select(source => source.Id.Replace('.', '_')).Order(), reads.Select(read => read.Name).Order());
        Assert.All(reads, read => Assert.DoesNotContain("https://", read.Result.GetRawText()));
        Assert.Equal(installed.Length, regular.Sources.Count);
    }

    private static Dictionary<string, string> Selections(Guid feed, string? omitted)
    {
        var selected = new Dictionary<string, string>
        {
            [Mail] = "inbox",
            [News] = feed.ToString(),
            [Calendar] = SelectedCalendar
        };
        if (omitted is not null)
            selected.Remove(omitted);
        return selected;
    }

    private static async Task<PersistedComposition> OpenPersistedAsync(PostgresTestDatabase database, string? omitted)
    {
        var factory = database.CreateNewsAndAgentsContextFactory();
        var owner = await QueueTestServices.CreateOwnerAsync(factory, "agent-owner");
        var feed = Guid.Empty;
        if (omitted != News)
        {
            feed = await NewsTestData.AddFeedAsync(factory, owner, "https://news.example.test/feed", "Synthetic feed");
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE news.subscriptions SET "LastSuccessfulRefreshAtUtc" = {Now} WHERE "OwnerId" = {owner} AND "Id" = {feed}
                """);
            await NewsTestData.AddEntryAsync(factory, owner, feed, "news-1", Sources[1].Title, Sources[1].Link, Now, privateFeed: false);
        }

        var builder = Host.CreateEmptyApplicationBuilder(null);
        var services = builder.Services;
        services.AddLogging();
        services.AddSingleton(factory);
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        services.AddJobSystemStore();
        var inputs = new CompositionInputs();
        ConfigureModules(builder.TayOs.AddPlatform().AddSystemDbContextFactory(), inputs, omitted, includeNews: true);
        var host = services.BuildServiceProvider();
        try
        {
            return new(host, await host.OpenUserAsync(owner), inputs, feed);
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }
    }

    private static TayOsTestHost OpenUnitHost(CompositionInputs inputs, string? omitted) => new TayOsTestHost()
        .With<IAgentScheduleStore>(new InMemoryAgentScheduleStore())
        .With<IPrivateAgentStore>(new InMemoryPrivateAgentStore())
        .With<IHiddenBuiltInAgentStore>(new InMemoryHiddenBuiltInAgentStore())
        .With<IAgentRunRecordStore>(new InMemoryAgentRunRecordStore())
        .With(Substitute.For<IJobStateStore>())
        .With(Substitute.For<ICalendarStore>())
        .With<ISharedCache>(new InMemorySharedCache())
        .With<IDataProtectionProvider>(new EphemeralDataProtectionProvider())
        .With<ITransientFailureDetector>(new TransientDatabaseFailureDetector())
        .With<TimeProvider>(new FakeTimeProvider(Now))
        .Configure(tayOs => ConfigureModules(tayOs, inputs, omitted, includeNews: false));

    private static void ConfigureModules(ITayOsBuilder tayOs, CompositionInputs inputs, string? omitted, bool includeNews)
    {
        tayOs.Builder.Configuration["AgentRuns:AllowHostedInference"] = "true";
        var services = tayOs.Builder.Services;
        services.AddSingleton(inputs.Grants);
        services.AddSingleton<IChatClient>(inputs.Chat);
        services.AddSingleton(inputs.Accounts);
        services.AddSingleton(inputs.Agenda);
        services.AddSingleton(inputs.MailOverrides);
        tayOs.AddAgents().AddBuiltInAgent(new(
            RegularId, "1", "Module reads", "Read selected sources.", "Summarize selected sources.",
            [.. Sources.Select(source => new BuiltInAgentTool(source.Id, Required: false))]))
            .AddFeatureProvider<IUserFeatureContext, SyntheticSources>(order: 100);
        if (omitted != Mail) UserMailOverrides.Register(tayOs.AddMail());
        if (includeNews && omitted != News) tayOs.AddNews();
        if (omitted != Calendar) tayOs.AddCalendar();
    }

    private sealed class CompositionInputs
    {
        public IMailContentSource MailContent { get; } = Substitute.For<IMailContentSource>();
        public ICalendarAgenda Agenda { get; } = Substitute.For<ICalendarAgenda>();
        public IUserAccountGrants Grants { get; } = Substitute.For<IUserAccountGrants>();
        public RecordingChat Chat { get; } = new();
        public IConnectedAccount[] Accounts { get; }
        public UserMailOverrides MailOverrides { get; }

        public CompositionInputs()
        {
            MailContent.ReadMessagesAsync("inbox", 5, Arg.Any<CancellationToken>()).Returns(
                [new MailContent("ref", "Sender", Sources[0].Title, "Untrusted synthetic excerpt.") { ProviderMessageId = "mail-1" }]);
            var inbox = Substitute.For<IInboxBriefings>();
            inbox.MailboxesAsync(Arg.Any<CancellationToken>()).Returns(
                [new("inbox", "Google", "Synthetic Inbox", InboxSyncStatus.Succeeded, Now, Now, null)]);
            MailOverrides = new UserMailOverrides { Content = _ => MailContent, Briefings = _ => inbox };
            var calendar = new ProviderCalendar("selected", "Synthetic calendar",
                [new("event-1", null, Sources[2].Title, Now.AddHours(1), Now.AddHours(2), null, null, "busy", "none", false)
                    { WebLink = Sources[2].Link }]);
            Agenda.ReadAsync(Arg.Any<CancellationToken>()).Returns(
                [new("calendar", "Synthetic account", new(Now, Now.AddDays(1), [calendar, new("other", "Other calendar", [])]), [], Now)]);
            Agenda.ReadIncludedCalendarAsync("calendar", "selected", Arg.Any<CancellationToken>())
                .Returns(new CalendarReadSelection(calendar, Guid.NewGuid()));
            var messageLinks = Substitute.For<IMessageLinkFeature>();
            messageLinks.WebLink("mail-1").Returns(Sources[0].Link);
            var kind = new AccountProviderKind("synthetic", "Synthetic");
            Accounts =
            [
                new ConnectedAccount("inbox", kind, "Synthetic Inbox", new FeatureCollection
                {
                    [typeof(IMessageLinkFeature)] = messageLinks,
                    [typeof(AccountAccess)] = new AccountAccess(MailAccountAccess.Read)
                }, NullChangeToken.Singleton),
                new ConnectedAccount("unreadable", kind, "Unshared", new FeatureCollection(), NullChangeToken.Singleton),
                new ConnectedAccount("calendar", kind, "Synthetic account", new FeatureCollection
                {
                    [typeof(AccountAccess)] = new AccountAccess(CalendarAccountAccess.Read)
                }, NullChangeToken.Singleton)
            ];
            Grants.ReadRevisionAsync<IInboxChangesFeature>("inbox", Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            Grants.ReadRevisionAsync<ICalendarReadFeature>("calendar", Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        }
    }

    private sealed class PersistedComposition(ServiceProvider host, IOpenTayOsUser user, CompositionInputs inputs, Guid feed)
        : IAsyncDisposable
    {
        public CompositionInputs Inputs => inputs;
        public Guid Feed => feed;
        public IUserAgents Agents => user.Agents;

        public async Task<RunObservation> RunAsync(string id, Dictionary<string, string> selected)
        {
            using var worker = ActivatorUtilities.CreateInstance<JobWorker>(host);
            var start = await Agents.BuiltIn.StartAsync(id, "1", selected, true, default);
            return start.RunId is { } runId
                ? new(start, await worker.ClaimAndRunAsync(default), await Agents.History.ReadAsync(runId, default))
                : new(start, false, null);
        }

        public async ValueTask DisposeAsync()
        {
            await user.DisposeAsync();
            await host.DisposeAsync();
        }
    }

    private sealed record RunObservation(BuiltInAgentStart Start, bool Ran, AgentRunDetail? Detail);

    private static AgentRunResult AssertCompleted(RunObservation observation, string text = "Synthetic result.")
    {
        Assert.Null(observation.Start.Error);
        Assert.IsType<Guid>(observation.Start.RunId);
        Assert.True(observation.Ran);
        var run = Assert.IsType<AgentRunDetail>(observation.Detail);
        Assert.Equal(WorkItemStatus.Completed, run.Run.Status);
        var result = Assert.IsType<AgentRunResult>(run.Result);
        Assert.Equal(text, result.Text);
        return result;
    }

    private sealed class SyntheticSources(IConnectedAccount[] accounts, ICalendarAgenda agenda, IChatClient chat, IUserAccountGrants grants)
        : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            foreach (var account in accounts)
                context.Host.Features.AddKeyed(account.Alias, account);
            context.Host.Features.Set(chat);
            context.Host.Features.Set(grants);
            if (context.Host.Features.Get<ICalendarAgenda>() is not null)
                context.Host.Features.Set(agenda);
            return next();
        }
    }

    private sealed class RecordingChat : IChatClient
    {
        public List<string> Prompts { get; } = [];
        public List<(string Name, JsonElement Result)> Reads { get; } = [];

        public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Prompts.Add(Assert.Single(messages).Text);
            await Assert.IsType<Func<CancellationToken, Task>>(options!.AdditionalProperties![AiChatOptions.BeforeDispatch])(cancellationToken);
            foreach (var tool in options.Tools ?? [])
            {
                var read = Assert.IsAssignableFrom<AIFunction>(tool);
                Reads.Add((tool.Name, Assert.IsType<JsonElement>(await read.InvokeAsync(new(), cancellationToken))));
            }
            return new(new ChatMessage(ChatRole.Assistant, "Synthetic result."));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
