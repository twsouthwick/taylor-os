using System.Security.Claims;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// The Messages digest on the real store: what narrowing an account's access hides, and a second source kind's digest as
/// the pane shows it. The job's prompt, reply validation and reuse are unit tested in <c>TayOs.Mail.Tests</c>.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MessageDigestTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static readonly MessageThread Dinner = Thread("mail.home.dinner", "Dinner Saturday", needsYou: false, hoursAgo: 2,
        ("Alex", "Dinner at 7?"));

    private const string TwoSummaries = """{"summaries":[{"thread":"t1","summary":"A."},{"thread":"t2","summary":"B."}],"topics":[{"title":"All","threads":["t1","t2"]}],"actions":""";

    [PostgresFact]
    public async Task NarrowingAccessHidesTheThreadAndNeutralizesItsSharedTopicTitle()
    {
        await using var host = await DigestHost.CreateAsync(postgres);
        var (alias, _) = await host.Test.ConnectAsync(host.Test.OwnerId, ConnectedAccountProviders.Google, "scoped");
        var thread = PaneThread("scoped", new(alias, new MessageSourceKind("Gmail"), MessageConnectionState.Connected, "Scoped"),
            "Restricted", "Hidden after narrowing.", needsYou: true);
        host.Threads.Add(host.Test.OwnerId, thread, Dinner);
        await host.RunAsync(new FakeAIAgent(TwoSummaries + """
            [{"thread":"t1","action":"Follow up","askedOf":"me","due":null,"dueText":null}]}
            """));
        var original = Assert.IsType<MessageDigest>(await host.ReadAsync());
        Assert.Equal(2, original.Threads.Count);
        var action = Assert.Single(original.ActionItems);
        Assert.Equal(thread.Key, action.ThreadKey);

        var store = host.Test.Alice.AccountConnections();
        var reconnect = Assert.IsType<ReconnectTarget>(await store.GetReconnectTargetAsync(ConnectedAccountProviders.Google, alias, default));
        Assert.Equal("reconnected", await store.SaveAsync(ConnectedAccountProviders.Google, reconnect, new("scoped", "Scoped"),
            new("synthetic-access", "synthetic-refresh", Now.AddHours(1), InboxDatabaseTest.GoogleClientId), default,
            access: ConnectedAccountAccess.CalendarRead));

        var digest = Assert.IsType<MessageDigest>(await host.ReadAsync());
        Assert.Equal(Dinner.Key, Assert.Single(digest.Threads).Key);
        var topic = Assert.Single(digest.Topics);
        Assert.Equal("Conversations", topic.Title);
        Assert.Equal([Dinner.Key], topic.ThreadKeys);
        Assert.Empty(digest.ActionItems);
        Assert.False(await host.Test.Alice.Mail.Digests
            .SetActionItemStateAsync(action.Key, ActionItemState.Done, Now, default));
    }

    [PostgresFact]
    public async Task ASecondSourceKindFlowsFromTheThreadListThroughTheDigestToThePane()
    {
        await using var host = await DigestHost.CreateAsync(postgres);
        var chatConnection = new MessageConnection("planning", new MessageSourceKind("Test chat"), MessageConnectionState.Connected,
            "Release room", Now.AddMinutes(-3));
        var chat = PaneThread("synthetic:release", chatConnection, "Release checklist", "Please post the checklist by Friday.", needsYou: true);
        var mail = PaneThread("mail.work.release", new("work", new MessageSourceKind("Outlook"), MessageConnectionState.Connected, "Work"),
            "Release schedule", "The release is on track.");
        host.Threads.Add(host.Test.OwnerId, chat, mail);
        var agent = new FakeAIAgent("""
            {"summaries":[{"thread":"t1","summary":"A checklist is requested."},{"thread":"t2","summary":"The release is on track."}],
             "topics":[{"title":"Release","threads":["t1","t2"]}],
             "actions":[{"thread":"t1","action":"Post the checklist","askedOf":"me","due":"2026-12-18","dueText":"by Friday"}]}
            """);
        await host.RunAsync(agent);

        await using var ui = new BunitContext();
        ui.JSInterop.SetupModule("./_content/TayOs.Panes/pane-layout.js").Setup<bool>("openDetail", _ => true).SetResult(false);
        ITayOsUser user = host.Test.Alice;
        ui.Services.AddCascadingValue(_ => user);
        ui.AddAuthorization().SetAuthorized("Alice").SetClaims(new Claim(OwnerIdentity.ClaimType, host.Test.OwnerId.ToString()));
        ui.Services.AddLogging()
            .AddSingleton<TimeProvider>(new FakeTimeProvider(Now))
            .AddSingleton<ITransientFailureDetector, TransientDatabaseFailureDetector>()
            .AddSharedPaneInputs();
        await new MessagesPaneInputs.Link().BindAsync(user, ui.Services);
        var tab = ui.Render<MessagesTab>(parameters => parameters.Add(t => t.Context,
            new PaneViewContext([], null, default, default, OwnerId: host.Test.OwnerId)));

        tab.WaitForAssertion(() => Assert.Equal(["Release checklist", "Release schedule"],
            tab.FindAll(".thread-row__subject").Select(element => element.TextContent).Order(StringComparer.Ordinal)));
        Assert.Contains("Release room (Test chat)", tab.Find(".messages-freshness").TextContent);
        Assert.Contains("Synced 3 minutes ago", tab.Find(".messages-freshness").TextContent);
        await Rail(tab, "Digest").ClickAsync(new());
        tab.WaitForAssertion(() => Assert.Equal("Release", tab.Find(".digest-topic h4").TextContent));
        Assert.Equal(["A checklist is requested.", "The release is on track."],
            tab.FindAll(".digest-summary").Select(element => element.TextContent));
        await Rail(tab, "Action items").ClickAsync(new());
        tab.WaitForAssertion(() =>
        {
            var item = tab.Find(".action-item");
            Assert.Equal("Post the checklist", item.QuerySelector(".action-text")?.TextContent);
            Assert.Equal("2026-12-18", item.QuerySelector("time")?.GetAttribute("datetime"));
        });
        await tab.Find(".action-item button.action-thread").ClickAsync(new());
        tab.WaitForAssertion(() => Assert.Equal("Release checklist", tab.Find(".pane-detail h3").TextContent));
        Assert.Single(agent.Runs);
    }

    private static AngleSharp.Dom.IElement Rail(IRenderedComponent<MessagesTab> tab, string text) =>
        tab.FindAll(".pane-rail-item").Single(item => item.QuerySelector(".pane-rail-item__text")?.TextContent == text);

    private static MessageThread PaneThread(string key, MessageConnection connection, string subject, string text, bool needsYou = false) =>
        new(key, connection, subject, Now.AddHours(-1), needsYou, ["Dana"], [new("Dana", Now.AddHours(-1), text)]);

    private static MessageThread Thread(string key, string subject, bool needsYou, int hoursAgo,
        params (string Sender, string Text)[] messages)
    {
        var alias = key.Split('.')[1];
        return new MessageThread(key, new MessageConnection(alias, new MessageSourceKind("Outlook"), MessageConnectionState.Connected, alias),
            subject, Now.AddHours(-hoursAgo), needsYou, [.. messages.Select(message => message.Sender).Distinct()],
            [.. messages.Select((message, index) => new ThreadMessage(message.Sender,
                Now.AddHours(-hoursAgo).AddMinutes(index - messages.Length), message.Text))]);
    }

    /// <summary>The mail module on PostgreSQL, with synthetic threads and a scripted Copilot agent per run.</summary>
    private sealed class DigestHost : IAsyncDisposable
    {
        private DigestHost(InboxDatabaseTest test, FakeThreadSource threads)
        {
            Test = test;
            Threads = threads;
        }

        public InboxDatabaseTest Test { get; }
        public FakeThreadSource Threads { get; }

        public static async Task<DigestHost> CreateAsync(PostgresFixture postgres)
        {
            var threads = new FakeThreadSource();
            InboxDatabaseTest? test = null;
            test = await InboxDatabaseTest.CreateAsync(postgres, services =>
            {
                services.AddSingleton<IAgentFactory>(new CurrentAgent(() => test!.Agent));
                services.AddSingleton(new UserMailOverrides { Threads = threads.For });
            });
            // The digest keeps only threads whose connection still exists.
            await ConnectAsync(test, test.OwnerId, "work", "home", "planning");
            return new DigestHost(test, threads);
        }

        private static async Task ConnectAsync(InboxDatabaseTest test, Guid owner, params string[] aliases)
        {
            await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(owner);
            db.Set<TayOs.Data.AccountConnection>().AddRange(aliases.Select(alias => new TayOs.Data.AccountConnection
            {
                OwnerId = owner, Alias = alias, Provider = "fake", CreatedAtUtc = Now
            }));
            await db.SaveChangesAsync();
        }

        /// <summary>Queues and runs Alice's digest, answered by <paramref name="agent"/>.</summary>
        public async Task<(Guid Job, JobOutcome Outcome)> RunAsync(Microsoft.Agents.AI.AIAgent agent)
        {
            Test.Agent = agent;
            var job = await Test.Orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"), "messages", "Refresh",
                Kind: MailJobKinds.DigestMessages));
            var id = Guid.Parse(job.Id);
            return (id, await Test.RunAsync(id));
        }

        public Task<MessageDigest?> ReadAsync() => Test.Alice.Mail.Digests.ReadAsync(default);

        public ValueTask DisposeAsync() => Test.DisposeAsync();
    }

    private sealed class CurrentAgent(Func<Microsoft.Agents.AI.AIAgent?> agent) : IAgentFactory
    {
        public ValueTask<Microsoft.Agents.AI.AIAgent> CreateAsync(Guid ownerId, AgentRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(agent() ?? throw new InvalidOperationException("No agent was set."));
    }
}
