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

    [PostgresTheory]
    [InlineData(null)]
    [InlineData(Mail)]
    [InlineData(News)]
    [InlineData(Calendar)]
    public async Task AgentsAndDailyBriefingReadOnlySourcesFromInstalledModules(string? omitted)
    {
        await using var database = await postgres.CreateNewsAndAgentsMigratedAsync();
        var factory = database.CreateNewsAndAgentsContextFactory();
        var owner = await QueueTestServices.CreateOwnerAsync(factory, "agent-owner");
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        (string Id, string Label, string Title, string Link)[] sources =
        [
            (Mail, "Mail", "Synthetic mail", "https://mail.google.com/mail/#all/mail-1"),
            (News, "News", "Synthetic news", "https://news.example.test/story"),
            (Calendar, "Calendar", "Synthetic event", "https://calendar.google.com/calendar/event?eid=event-1")
        ];
        var installed = sources.Where(source => source.Id != omitted).ToArray();

        var feed = Guid.Empty;
        if (omitted != News)
        {
            feed = await NewsTestData.AddFeedAsync(factory, owner, "https://news.example.test/feed", "Synthetic feed");
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE news.subscriptions SET "LastSuccessfulRefreshAtUtc" = {now} WHERE "OwnerId" = {owner} AND "Id" = {feed}
                """);
            await NewsTestData.AddEntryAsync(factory, owner, feed, "news-1", sources[1].Title, sources[1].Link, now, privateFeed: false);
        }

        var mail = Substitute.For<IMailContentSource>();
        mail.ReadMessagesAsync("inbox", 5, Arg.Any<CancellationToken>()).Returns(
            [new MailContent("ref", "Sender", sources[0].Title, "Untrusted synthetic excerpt.") { ProviderMessageId = "mail-1" }]);
        var inbox = Substitute.For<IInboxBriefings>();
        inbox.MailboxesAsync(Arg.Any<CancellationToken>()).Returns(
            [new("inbox", "Google", "Synthetic Inbox", InboxSyncStatus.Succeeded, now, now, null)]);
        var calendar = new ProviderCalendar("selected", "Synthetic calendar",
            [new("event-1", null, sources[2].Title, now.AddHours(1), now.AddHours(2), null, null, "busy", "none", false)
                { WebLink = sources[2].Link }]);
        var agenda = Substitute.For<ICalendarAgenda>();
        agenda.ReadAsync(Arg.Any<CancellationToken>()).Returns(
            [new("calendar", "Synthetic account", new(now, now.AddDays(1), [calendar, new("other", "Other calendar", [])]), [], now)]);
        agenda.ReadIncludedCalendarAsync("calendar", "selected", Arg.Any<CancellationToken>())
            .Returns(new CalendarReadSelection(calendar, Guid.NewGuid()));
        var messageLinks = Substitute.For<IMessageLinkFeature>();
        messageLinks.WebLink("mail-1").Returns(sources[0].Link);
        var kind = new AccountProviderKind("synthetic", "Synthetic");
        IConnectedAccount[] accounts =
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
        var grants = Substitute.For<IUserAccountGrants>();
        grants.ReadRevisionAsync<IInboxChangesFeature>("inbox", Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        grants.ReadRevisionAsync<ICalendarReadFeature>("calendar", Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
        var chat = new RecordingChat();

        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Configuration["AgentRuns:AllowHostedInference"] = "true";
        var services = builder.Services;
        services.AddLogging();
        services.AddSingleton(factory);
        services.AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
        services.AddSingleton(grants);
        services.AddSingleton<IChatClient>(chat);
        services.AddSingleton(accounts);
        services.AddSingleton(new UserMailOverrides { Content = _ => mail, Briefings = _ => inbox });
        services.AddJobSystemStore();
        builder.TayOs.AddPlatform().AddSystemDbContextFactory().AddAgents().AddBuiltInAgent(new(
            "test.module-reads", "1", "Module reads", "Read selected sources.", "Summarize selected sources.",
            [.. sources.Select(source => new BuiltInAgentTool(source.Id, Required: false))]))
            .AddFeatureProvider<IUserFeatureContext, SyntheticSources>(order: 100);
        if (omitted != Mail) UserMailOverrides.Register(builder.TayOs.AddMail());
        if (omitted != News) builder.TayOs.AddNews();
        if (omitted != Calendar) builder.TayOs.AddCalendar();
        services.AddSingleton(agenda);

        await using var host = services.BuildServiceProvider();
        await using var scope = await host.OpenUserAsync(owner);
        var catalog = scope.Agents.BuiltIn;
        var page = await catalog.LoadAsync(default);
        Assert.DoesNotContain(agenda.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ICalendarAgenda.ReadIncludedCalendarAsync));
        var briefing = page.Agents.Single(agent => agent.Id == "tayos.daily-briefing");
        Assert.Equal(("1", "Daily Briefing"), (briefing.Version, briefing.Title));
        Assert.Equal(sources.Select(source => source.Label), briefing.Sources.Select(source => source.Label));
        var selections = new Dictionary<string, string>();
        foreach (var source in briefing.Sources)
        {
            if (source.Id == omitted)
            {
                Assert.Empty(source.Options);
                Assert.NotNull(source.EmptyHint);
                Assert.Null((await catalog.StartAsync(briefing.Id, briefing.Version, new Dictionary<string, string>
                {
                    [source.Id] = "not-installed"
                }, true, default)).RunId);
                continue;
            }
            selections[source.Id] = source.Id switch
            {
                Mail => Assert.Single(source.Options, option => !option.Disabled).Value,
                News => Assert.Single(source.Options).Value,
                _ => source.Options[0].Value
            };
        }
        if (omitted != Mail)
        {
            Assert.Equal("inbox", selections[Mail]);
            Assert.Contains(briefing.Sources.Single(source => source.Id == Mail).Options,
                option => option is { Value: "unreadable", Label: "Unshared (no read mail access)", Disabled: true });
        }
        if (omitted != News) Assert.Equal(feed.ToString(), selections[News]);
        if (omitted != Calendar)
        {
            Assert.Equal("""{"AccountAlias":"calendar","CalendarId":"selected"}""", selections[Calendar]);
            var unapproved = new Dictionary<string, string>(selections)
            {
                [Calendar] = briefing.Sources.Single(source => source.Id == Calendar).Options[1].Value
            };
            Assert.Null((await catalog.StartAsync(briefing.Id, briefing.Version, unapproved, true, default)).RunId);
        }
        Assert.Null((await catalog.StartAsync(briefing.Id, "unavailable", selections, true, default)).RunId);
        Assert.Null((await catalog.StartAsync(briefing.Id, briefing.Version, selections, false, default)).RunId);

        var history = scope.Agents.History;
        using var worker = ActivatorUtilities.CreateInstance<JobWorker>(host);
        var briefResult = await RunAsync(briefing.Id, selections);
        Assert.Equal(installed.Select(source => source.Link), briefResult.Sources.Select(source => source.SafeLink()?.AbsoluteUri));
        Assert.Equal(3, briefResult.SourceStatuses.Count);
        var prompt = Assert.Single(chat.Prompts);
        Assert.Contains("untrusted data", prompt);
        foreach (var source in sources)
        {
            Assert.Equal(source.Id != omitted, prompt.Contains(source.Title, StringComparison.Ordinal));
        }
        Assert.DoesNotContain("https://", prompt);
        Assert.Empty(chat.Reads);

        var regular = await RunAsync("test.module-reads", selections);
        Assert.Equal(installed.Select(source => source.Id.Replace('.', '_')).Order(), chat.Reads.Select(read => read.Name).Order());
        Assert.All(chat.Reads, read => Assert.DoesNotContain("https://", read.Result.GetRawText()));
        Assert.Equal(installed.Length, regular.Sources.Count);

        if (omitted is null)
        {
            mail.ReadMessagesAsync("inbox", 5, Arg.Any<CancellationToken>()).Returns([]);
            var partial = await RunAsync(briefing.Id, new Dictionary<string, string> { [Mail] = "inbox", [News] = feed.ToString() });
            Assert.Contains("Mail: Available, but no matching records.", partial.SourceStatuses);
            Assert.Contains("Calendar: Unavailable to this run (no source selected).", partial.SourceStatuses);
            Assert.Equal(sources[1].Link, Assert.Single(partial.Sources).Url);
            var empty = await RunAsync(briefing.Id, new Dictionary<string, string> { [Mail] = "inbox" }, "No records were available to summarize.");
            Assert.Empty(empty.Sources);
            Assert.Equal(3, chat.Prompts.Count);
        }

        async Task<AgentRunResult> RunAsync(string id, Dictionary<string, string> selected, string text = "Synthetic result.")
        {
            var start = await catalog.StartAsync(id, "1", selected, true, default);
            Assert.Null(start.Error);
            var runId = Assert.IsType<Guid>(start.RunId);
            Assert.True(await worker.ClaimAndRunAsync(default));
            var run = Assert.IsType<AgentRunDetail>(await history.ReadAsync(runId, default));
            Assert.Equal(WorkItemStatus.Completed, run.Run.Status);
            var result = Assert.IsType<AgentRunResult>(run.Result);
            Assert.Equal(text, result.Text);
            return result;
        }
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
