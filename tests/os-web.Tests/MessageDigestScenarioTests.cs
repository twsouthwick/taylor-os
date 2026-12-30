using Microsoft.Extensions.DependencyInjection;
using TayOs.Models;
using TayOs.Services;
using TayOs.Testing.Fakes;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
using Xunit;

namespace TayOs.Tests;

/// <summary>
/// The saved digest and action marks honor the current database grants.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MessageDigestScenarioTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private const string TwoSummaries = """{"summaries":[{"thread":"t1","summary":"A."},{"thread":"t2","summary":"B."}],"topics":[{"title":"All","threads":["t1","t2"]}],"actions":""";

    [PostgresFact]
    public async Task NarrowingAccessHidesTheThreadAndNeutralizesItsSharedTopicTitle()
    {
        // Arrange
        var threads = new FakeThreadSource();
        await using var test = await InboxDatabaseTest.CreateAsync(postgres,
            services => services.AddSingleton(new UserMailOverrides { Threads = threads.For }));
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "scoped");
        var (home, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "home");
        var thread = Thread("scoped", new(alias, new MessageSourceKind("Gmail"), MessageConnectionState.Connected, "Scoped"),
            "Restricted", "Hidden after narrowing.", needsYou: true);
        var dinner = Thread("dinner", new(home, new MessageSourceKind("Gmail"), MessageConnectionState.Connected, "Home"),
            "Dinner Saturday", "Dinner at 7?");
        threads.Add(test.OwnerId, thread, dinner);
        test.Agent = new FakeAIAgent(TwoSummaries + """
            [{"thread":"t1","action":"Follow up","askedOf":"me","due":null,"dueText":null}]}
            """);
        var job = await test.Orchestrator.QueueAsync(new TabWorkRequest("digest-before-narrowing", "messages", "Refresh",
            Kind: MailJobKinds.DigestMessages));
        await test.RunAsync(Guid.Parse(job.Id));
        var original = Assert.IsType<MessageDigest>(await test.Alice.Mail.Digests.ReadAsync(default));
        Assert.Equal(2, original.Threads.Count);
        var action = Assert.Single(original.ActionItems);
        Assert.Equal(thread.Key, action.ThreadKey);

        var store = test.Alice.AccountConnections();
        var reconnect = Assert.IsType<ReconnectTarget>(await store.GetReconnectTargetAsync(ConnectedAccountProviders.Google, alias, default));

        // Act
        var result = await store.SaveAsync(ConnectedAccountProviders.Google, reconnect, new("scoped", "Scoped"),
            new("synthetic-access", "synthetic-refresh", Now.AddHours(1), InboxDatabaseTest.GoogleClientId), default,
            access: ConnectedAccountAccess.CalendarRead);

        // Assert
        Assert.Equal("reconnected", result);
        var digest = Assert.IsType<MessageDigest>(await test.Alice.Mail.Digests.ReadAsync(default));
        Assert.Equal(dinner.Key, Assert.Single(digest.Threads).Key);
        var topic = Assert.Single(digest.Topics);
        Assert.Equal("Conversations", topic.Title);
        Assert.Equal([dinner.Key], topic.ThreadKeys);
        Assert.Empty(digest.ActionItems);
        Assert.False(await test.Alice.Mail.Digests
            .SetActionItemStateAsync(action.Key, ActionItemState.Done, Now, default));
    }

    private static MessageThread Thread(string key, MessageConnection connection, string subject, string text, bool needsYou = false) =>
        new(key, connection, subject, Now.AddHours(-1), needsYou, ["Dana"], [new("Dana", Now.AddHours(-1), text)]);
}
