using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Messages;
using TayOs.Mail;
using TayOs.Services;
using TayOs.Testing.Fakes;
using TayOs.Tests.Fakes;
using TayOs.Tests.Infrastructure;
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
        using var services = new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();
        var alice = await CreateAsync(Alice);
        var bob = await CreateAsync(Bob);
        var keys = new[] { mine.Key, theirs.Key };

        Assert.Equal(mine.Key, Assert.Single(await alice.ReadThreadsAsync(keys, default)).Key);
        Assert.Equal(theirs.Key, Assert.Single(await bob.ReadThreadsAsync(keys, default)).Key);

        // A thread link is read by key alone, so another owner's key is not found.
        var detail = await alice.ReadThreadAsync(mine.Key, default);
        Assert.Equal(("Alice release", "Release room", "Alice's notes."),
            (detail!.Thread.Subject, detail.Connection.DisplayName, Assert.Single(detail.Messages).Preview));
        Assert.Null(await alice.ReadThreadAsync(theirs.Key, default));

        async Task<IMessagesPaneSource> CreateAsync(Guid owner)
        {
            var user = TestUsers.Features(owner);
            var mail = Substitute.For<IUserMail>();
            mail.Threads.Returns(new FakeThreadSource(owner).Add(Alice, mine).Add(Bob, theirs));
            user.Features.Set(mail);
            await new MessagesPaneInputs.Link().BindAsync(user, services);
            return Assert.IsAssignableFrom<IMessagesPaneSource>(user.Features.Get<IMessagesPaneSource>());
        }
    }

    private static MessageThread Thread(string key, MessageConnection connection, string subject, string text, bool needsYou = false) =>
        new(key, connection, subject, Now.AddHours(-1), needsYou, ["Dana"], [new("Dana", Now.AddHours(-1), text)]);
}
