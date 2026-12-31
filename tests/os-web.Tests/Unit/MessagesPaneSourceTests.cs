using Microsoft.AspNetCore.Http.Features;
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

    // Both owners use the same connection alias; the keys are opaque and owner-specific.
    private static readonly MessageThread Mine = Thread("synthetic:alice", Chat, "Alice release", "Alice's notes.");
    private static readonly MessageThread Theirs = Thread("synthetic:bob", Chat, "Bob release", "Bob's notes.");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookingUpGuessedKeysOnlyReturnsTheCallersThreads(bool asAlice)
    {
        // Arrange
        using var services = Services();
        var source = await CreateAsync(asAlice ? Alice : Bob, services);
        var keys = new[] { Mine.Key, Theirs.Key };

        // Act
        var threads = await source.ReadThreadsAsync(keys, default);

        // Assert
        Assert.Equal(asAlice ? Mine.Key : Theirs.Key, Assert.Single(threads).Key);
    }

    [Fact]
    public async Task AThreadLinkReadsTheCallersThreadWithItsConnectionAndMessages()
    {
        // Arrange
        using var services = Services();
        var alice = await CreateAsync(Alice, services);

        // Act
        var detail = await alice.ReadThreadAsync(Mine.Key, default);

        // Assert
        Assert.Equal(("Alice release", "Release room", "Alice's notes."),
            (detail!.Thread.Subject, detail.Connection.DisplayName, Assert.Single(detail.Messages).Preview));
    }

    [Fact]
    public async Task AThreadLinkToAnotherOwnersKeyIsNotFound()
    {
        // Arrange
        using var services = Services();
        var alice = await CreateAsync(Alice, services);

        // Act
        // A thread link is read by key alone, so another owner's key is not found.
        var detail = await alice.ReadThreadAsync(Theirs.Key, default);

        // Assert
        Assert.Null(detail);
    }

    private static ServiceProvider Services() =>
        new ServiceCollection().AddSingleton(TimeProvider.System).BuildServiceProvider();

    private static async Task<IMessagesPaneSource> CreateAsync(Guid owner, IServiceProvider services)
    {
        var user = TestUsers.Features(owner);
        var mail = Substitute.For<IUserMail>();
        mail.Threads.Returns(new FakeThreadSource(owner).Add(Alice, Mine).Add(Bob, Theirs));
        user.Features.Set(mail);
        await new MessagesPaneInputs.Link().BindAsync(user, services);
        return user.Features.GetRequiredFeature<IMessagesPaneSource>();
    }

    private static MessageThread Thread(string key, MessageConnection connection, string subject, string text, bool needsYou = false) =>
        new(key, connection, subject, Now.AddHours(-1), needsYou, ["Dana"], [new("Dana", Now.AddHours(-1), text)]);
}
