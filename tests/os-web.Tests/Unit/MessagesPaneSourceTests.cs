using Microsoft.Extensions.DependencyInjection;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Services;
using TayOs.Tests.Fakes;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class MessagesPaneSourceTests
{
    private static readonly Guid Alice = Guid.NewGuid();
    private static readonly Guid Bob = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly MessageConnection Chat = new("planning", new MessageSourceKind("Test chat"),
        MessageConnectionState.Connected, "Release room", Now.AddMinutes(-3));

    [Fact]
    public async Task LookingUpGuessedKeysOnlyReturnsTheCallersThreads()
    {
        // Both owners use the same connection alias; the keys are opaque and owner-specific.
        var mine = Thread("synthetic:alice", Chat, "Alice release", "Alice's notes.");
        var theirs = Thread("synthetic:bob", Chat, "Bob release", "Bob's notes.");
        ServiceProvider Create(Guid owner) => new ServiceCollection()
            .AddSingleton<IMessageThreadSource>(new FakeThreadSource(new TayOs.Tests.Infrastructure.TestCurrentUser(owner))
                .Add(Alice, mine).Add(Bob, theirs))
            .AddMessagesPaneInputs()
            .BuildServiceProvider();
        await using var alice = Create(Alice);
        await using var bob = Create(Bob);
        var keys = new[] { mine.Key, theirs.Key };

        Assert.Equal(mine.Key, Assert.Single(await alice.GetRequiredService<IMessagesPaneSource>().ReadThreadsAsync(keys, default)).Key);
        Assert.Equal(theirs.Key, Assert.Single(await bob.GetRequiredService<IMessagesPaneSource>().ReadThreadsAsync(keys, default)).Key);

        // A thread link is read by key alone, so another owner's key is not found.
        var detail = await alice.GetRequiredService<IMessagesPaneSource>().ReadThreadAsync(mine.Key, default);
        Assert.Equal(("Alice release", "Release room", "Alice's notes."),
            (detail!.Thread.Subject, detail.Connection.DisplayName, Assert.Single(detail.Messages).Preview));
        Assert.Null(await alice.GetRequiredService<IMessagesPaneSource>().ReadThreadAsync(theirs.Key, default));
    }

    private static MessageThread Thread(string key, MessageConnection connection, string subject, string text, bool needsYou = false) =>
        new(key, connection, subject, Now.AddHours(-1), needsYou, ["Dana"], [new("Dana", Now.AddHours(-1), text)]);
}
