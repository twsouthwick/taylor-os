using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Security;
using Xunit;
using static TayOs.Tests.Infrastructure.SyntheticDkim;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OneClickUnsubscribeVerifierTests
{
    [Fact]
    public async Task ValidSignatureOverBothHeadersIsAvailable()
    {
        // Arrange
        var verifier = Verifier(new KeyRecords());

        // Act
        var result = await verifier.VerifyAsync(Signed(), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.Available, result.Status);
        Assert.Equal(Endpoint, result.Endpoint!.AbsoluteUri);
        Assert.Equal(Domain, result.SigningDomain);
    }

    [Fact]
    public async Task VerifiesOnlyTheSignedBytesInAnArraySlice()
    {
        // Arrange
        var signed = Signed();
        var prefix = "List-Unsubscribe: <https://outside.example.test/u>\r\n"u8;
        var suffix = "\r\nNot part of the signed body\r\n"u8;
        var framed = new byte[prefix.Length + signed.Length + suffix.Length];
        prefix.CopyTo(framed);
        signed.CopyTo(framed, prefix.Length);
        suffix.CopyTo(framed.AsSpan(prefix.Length + signed.Length));

        // Act
        var result = await Verifier(new KeyRecords()).VerifyAsync(framed.AsMemory(prefix.Length, signed.Length), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.Available, result.Status);
        Assert.Equal(Endpoint, result.Endpoint!.AbsoluteUri);
        Assert.Equal(Domain, result.SigningDomain);
    }

    [Fact]
    public async Task SignatureThatOmitsThePostHeaderDoesNotCountAndNeedsNoKeyLookup()
    {
        // Arrange
        var keys = new KeyRecords();

        // Act
        var result = await Verifier(keys).VerifyAsync(Signed(headers: ["From", "Subject", "List-Unsubscribe"]), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.HeadersNotSigned, result.Status);
        Assert.Null(result.Endpoint);
        Assert.Equal(0, keys.Queries);
    }

    [Fact]
    public async Task BodyAlteredAfterSigningIsInvalid()
    {
        // Arrange
        var raw = Signed();
        var text = System.Text.Encoding.ASCII.GetString(raw).Replace("Weekly news", "Altered news", StringComparison.Ordinal);

        // Act
        var result = await Verifier(new KeyRecords()).VerifyAsync(System.Text.Encoding.ASCII.GetBytes(text), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.SignatureInvalid, result.Status);
    }

    [Fact]
    public async Task UnsignedMessageIsNotSigned()
    {
        // Arrange

        // Act
        var result = await Verifier(new KeyRecords()).VerifyAsync(Serialize(Message()), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.NotSigned, result.Status);
    }

    [Fact]
    public async Task DuplicateUnsignedListUnsubscribePrependedIsUnavailable()
    {
        // Arrange
        var text = "List-Unsubscribe: <https://attacker.example.test/u>\r\n" + System.Text.Encoding.ASCII.GetString(Signed());

        // Act
        var result = await Verifier(new KeyRecords()).VerifyAsync(System.Text.Encoding.ASCII.GetBytes(text), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.NoOneClickHeaders, result.Status);
        Assert.Null(result.Endpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyLookupFailureMeansUnavailable(bool throws)
    {
        // Arrange
        var keys = new KeyRecords { Failure = throws ? new TimeoutException("Synthetic timeout") : null, Status = DkimKeyLookupStatus.Failed };

        // Act
        var result = await Verifier(keys).VerifyAsync(Signed(), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.KeyLookupFailed, result.Status);
        Assert.Equal(1, keys.Queries);
    }

    [Theory]
    [InlineData("<http://lists.example.test/u>")]
    [InlineData("<https://127.0.0.1/u>")]
    [InlineData("<https://lists.example.test:8443/u>")]
    [InlineData("<mailto:unsubscribe@example.test>")]
    [InlineData("<https://one.example.test/u>, <https://two.example.test/u>")]
    public async Task UnsupportedEndpointIsUnavailableWithoutKeyLookup(string list)
    {
        // Arrange
        var keys = new KeyRecords();

        // Act
        var result = await Verifier(keys).VerifyAsync(Signed(list: list), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.UnsupportedEndpoint, result.Status);
        Assert.Equal(0, keys.Queries);
    }

    [Fact]
    public async Task OnlyTheOneClickPostValueOptsIn()
    {
        // Arrange

        // Act
        var result = await Verifier(new KeyRecords()).VerifyAsync(Signed(post: "List-Unsubscribe=Other"), default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.NoOneClickHeaders, result.Status);
    }

    [Fact]
    public async Task OversizeMessageIsTooLarge()
    {
        // Arrange
        var raw = new byte[IOneClickUnsubscribeVerifier.MaxMessageBytes + 1];

        // Act
        var result = await Verifier(new KeyRecords()).VerifyAsync(raw, default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.TooLarge, result.Status);
    }

    [Fact]
    public async Task BatchChecksTheNewestMessagePerGroupUpToTheLimit()
    {
        // Arrange
        var messages = new RawMessages { ["new"] = Signed(), ["old"] = Serialize(Message()) };
        var candidates = new List<OneClickUnsubscribeCandidate>
        {
            new("g0", "old", DateTimeOffset.UnixEpoch),
            new("g0", "new", DateTimeOffset.UnixEpoch.AddDays(1)),
            new("gone", "missing", DateTimeOffset.UnixEpoch.AddDays(2))
        };
        // Older groups past the limit are not read.
        candidates.AddRange(Enumerable.Range(1, IOneClickUnsubscribeVerifier.MaxGroups)
            .Select(i => new OneClickUnsubscribeCandidate($"extra{i}", "missing", DateTimeOffset.UnixEpoch.AddHours(-i))));

        // Act
        var results = await Verifier(new KeyRecords()).VerifyCandidatesAsync(messages, candidates, _ => Task.CompletedTask, default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.Available, results["g0"].Status);
        Assert.Equal(OneClickUnsubscribeStatus.MessageGone, results["gone"].Status);
        Assert.Equal(IOneClickUnsubscribeVerifier.MaxGroups, messages.Reads.Count);
        Assert.DoesNotContain("old", messages.Reads);
        Assert.Equal(OneClickUnsubscribeStatus.NotChecked, results[$"extra{IOneClickUnsubscribeVerifier.MaxGroups - 1}"].Status);
        Assert.Equal(OneClickUnsubscribeStatus.NotChecked, results[$"extra{IOneClickUnsubscribeVerifier.MaxGroups}"].Status);
    }

    [Fact]
    public async Task BatchStopsAtTheDeadline()
    {
        // Arrange
        var time = new FakeTimeProvider();
        var messages = new RawMessages { ["m1"] = Signed(), ["m2"] = Signed() };
        messages.BeforeRead = id =>
        {
            if (id == "m2") time.Advance(IOneClickUnsubscribeVerifier.Deadline);
        };
        OneClickUnsubscribeCandidate[] candidates =
        [
            new("first", "m1", DateTimeOffset.UnixEpoch.AddDays(1)),
            new("second", "m2", DateTimeOffset.UnixEpoch)
        ];

        // Act
        var results = await Verifier(new KeyRecords(), time).VerifyCandidatesAsync(messages, candidates, _ => Task.CompletedTask, default);

        // Assert
        Assert.Equal(OneClickUnsubscribeStatus.Available, results["first"].Status);
        Assert.Equal(OneClickUnsubscribeStatus.NotChecked, results["second"].Status);
    }

    [Fact]
    public async Task BatchPropagatesAReconnectFailure()
    {
        // Arrange
        var messages = new RawMessages { Failure = new AccountProviderException(AccountProviderFailure.ReconnectRequired) };
        OneClickUnsubscribeCandidate[] candidates = [new("g", "m", DateTimeOffset.UnixEpoch)];
        var verifier = Verifier(new KeyRecords());

        // Act
        var ex = await Record.ExceptionAsync(() =>
            verifier.VerifyCandidatesAsync(messages, candidates, _ => Task.CompletedTask, default));

        // Assert
        Assert.Equal(AccountProviderFailure.ReconnectRequired, Assert.IsType<AccountProviderException>(ex).Failure);
    }

    [Fact]
    public async Task BatchPropagatesAFailedGrantCheck()
    {
        // Arrange
        OneClickUnsubscribeCandidate[] candidates = [new("g", "m", DateTimeOffset.UnixEpoch)];
        var verifier = Verifier(new KeyRecords());

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.VerifyCandidatesAsync(new RawMessages(), candidates,
            _ => throw new InvalidOperationException("Grant changed."), default));
    }

    private static IOneClickUnsubscribeVerifier Verifier(KeyRecords keys, TimeProvider? time = null)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Services.AddLogging().AddSingleton<IDkimKeyRecords>(keys).AddSingleton(time ?? TimeProvider.System);
        builder.TayOs.AddMail();
        return builder.Services.BuildServiceProvider().GetRequiredService<IOneClickUnsubscribeVerifier>();
    }
}
