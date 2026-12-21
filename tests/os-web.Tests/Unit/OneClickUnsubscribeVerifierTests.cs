using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Security;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class OneClickUnsubscribeVerifierTests
{
    private const string Domain = "news.example.test";
    private const string Selector = "s1";
    private const string Endpoint = "https://lists.example.test/u/synthetic?ref=encoded%2Bvalue";
    private static readonly string[] BothHeaders = ["From", "Subject", "List-Unsubscribe", "List-Unsubscribe-Post"];
    private static readonly RSA Key = RSA.Create(2048);

    [Fact]
    public async Task ValidSignatureOverBothHeadersIsAvailable()
    {
        var verifier = Verifier(new KeyRecords());

        var result = await verifier.VerifyAsync(Signed(), default);

        Assert.Equal(OneClickUnsubscribeStatus.Available, result.Status);
        Assert.Equal(Endpoint, result.Endpoint!.AbsoluteUri);
        Assert.Equal(Domain, result.SigningDomain);
    }

    [Fact]
    public async Task SignatureThatOmitsThePostHeaderDoesNotCountAndNeedsNoKeyLookup()
    {
        var keys = new KeyRecords();

        var result = await Verifier(keys).VerifyAsync(Signed(headers: ["From", "Subject", "List-Unsubscribe"]), default);

        Assert.Equal(OneClickUnsubscribeStatus.HeadersNotSigned, result.Status);
        Assert.Null(result.Endpoint);
        Assert.Equal(0, keys.Queries);
    }

    [Fact]
    public async Task BodyAlteredAfterSigningIsInvalid()
    {
        var raw = Signed();
        var text = System.Text.Encoding.ASCII.GetString(raw).Replace("Weekly news", "Altered news", StringComparison.Ordinal);

        var result = await Verifier(new KeyRecords()).VerifyAsync(System.Text.Encoding.ASCII.GetBytes(text), default);

        Assert.Equal(OneClickUnsubscribeStatus.SignatureInvalid, result.Status);
    }

    [Fact]
    public async Task UnsignedMessageIsNotSigned()
    {
        var result = await Verifier(new KeyRecords()).VerifyAsync(Serialize(Message()), default);

        Assert.Equal(OneClickUnsubscribeStatus.NotSigned, result.Status);
    }

    [Fact]
    public async Task DuplicateUnsignedListUnsubscribePrependedIsUnavailable()
    {
        var text = "List-Unsubscribe: <https://attacker.example.test/u>\r\n" + System.Text.Encoding.ASCII.GetString(Signed());

        var result = await Verifier(new KeyRecords()).VerifyAsync(System.Text.Encoding.ASCII.GetBytes(text), default);

        Assert.Equal(OneClickUnsubscribeStatus.NoOneClickHeaders, result.Status);
        Assert.Null(result.Endpoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyLookupFailureMeansUnavailable(bool throws)
    {
        var keys = new KeyRecords { Failure = throws ? new TimeoutException("Synthetic timeout") : null, Status = DkimKeyLookupStatus.Failed };

        var result = await Verifier(keys).VerifyAsync(Signed(), default);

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
        var keys = new KeyRecords();

        var result = await Verifier(keys).VerifyAsync(Signed(list: list), default);

        Assert.Equal(OneClickUnsubscribeStatus.UnsupportedEndpoint, result.Status);
        Assert.Equal(0, keys.Queries);
    }

    [Fact]
    public async Task OnlyTheOneClickPostValueOptsIn()
    {
        var result = await Verifier(new KeyRecords()).VerifyAsync(Signed(post: "List-Unsubscribe=Other"), default);

        Assert.Equal(OneClickUnsubscribeStatus.NoOneClickHeaders, result.Status);
    }

    [Fact]
    public async Task OversizeMessageIsTooLarge()
    {
        var raw = new byte[IOneClickUnsubscribeVerifier.MaxMessageBytes + 1];

        var result = await Verifier(new KeyRecords()).VerifyAsync(raw, default);

        Assert.Equal(OneClickUnsubscribeStatus.TooLarge, result.Status);
    }

    [Fact]
    public async Task BatchChecksTheNewestMessagePerGroupUpToTheLimit()
    {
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

        var results = await Verifier(new KeyRecords()).VerifyCandidatesAsync(messages, candidates, _ => Task.CompletedTask, default);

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

        var results = await Verifier(new KeyRecords(), time).VerifyCandidatesAsync(messages, candidates, _ => Task.CompletedTask, default);

        Assert.Equal(OneClickUnsubscribeStatus.Available, results["first"].Status);
        Assert.Equal(OneClickUnsubscribeStatus.NotChecked, results["second"].Status);
    }

    [Fact]
    public async Task BatchPropagatesReconnectAndAuthorizationFailures()
    {
        var messages = new RawMessages { Failure = new AccountProviderException(AccountProviderFailure.ReconnectRequired) };
        OneClickUnsubscribeCandidate[] candidates = [new("g", "m", DateTimeOffset.UnixEpoch)];
        var verifier = Verifier(new KeyRecords());

        var ex = await Assert.ThrowsAsync<AccountProviderException>(() =>
            verifier.VerifyCandidatesAsync(messages, candidates, _ => Task.CompletedTask, default));
        Assert.Equal(AccountProviderFailure.ReconnectRequired, ex.Failure);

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

    private static MimeMessage Message(string list = $"<mailto:u@example.test>, <{Endpoint}>",
        string post = "List-Unsubscribe=One-Click")
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("News", "news@" + Domain));
        message.To.Add(new MailboxAddress("Reader", "reader@example.test"));
        message.Subject = "Weekly";
        message.Headers.Add("List-Unsubscribe", list);
        message.Headers.Add("List-Unsubscribe-Post", post);
        message.Body = new TextPart("plain") { Text = "Weekly news\r\n" };
        return message;
    }

    private static byte[] Signed(string[]? headers = null, string list = $"<mailto:u@example.test>, <{Endpoint}>",
        string post = "List-Unsubscribe=One-Click")
    {
        var message = Message(list, post);
        var signer = new DkimSigner(DotNetUtilities.GetRsaKeyPair(Key).Private, Domain, Selector, DkimSignatureAlgorithm.RsaSha256)
        {
            HeaderCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed,
            BodyCanonicalizationAlgorithm = DkimCanonicalizationAlgorithm.Relaxed
        };
        message.Prepare(EncodingConstraint.SevenBit);
        signer.Sign(message, headers ?? BothHeaders);
        return Serialize(message);
    }

    private static byte[] Serialize(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    private sealed class KeyRecords : IDkimKeyRecords
    {
        public int Queries { get; private set; }
        public DkimKeyLookupStatus Status { get; init; } = DkimKeyLookupStatus.Found;
        public Exception? Failure { get; init; }

        public Task<DkimKeyLookup> QueryTxtAsync(string name, CancellationToken ct)
        {
            Queries++;
            Assert.Equal($"{Selector}._domainkey.{Domain}", name);
            if (Failure is not null) throw Failure;
            return Task.FromResult(Status == DkimKeyLookupStatus.Found
                ? new DkimKeyLookup(Status, [$"v=DKIM1; k=rsa; p={Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo())}"])
                : new DkimKeyLookup(Status, []));
        }
    }

    private sealed class RawMessages : Dictionary<string, byte[]>, IRawMessageFeature
    {
        public List<string> Reads { get; } = [];
        public Action<string>? BeforeRead { get; set; }
        public Exception? Failure { get; init; }

        public async Task<RawMessage> ReadAsync(string messageId, int maxBytes, ProviderRequestCheck authorize, CancellationToken ct)
        {
            await authorize(ct);
            BeforeRead?.Invoke(messageId);
            ct.ThrowIfCancellationRequested();
            if (Failure is not null) throw Failure;
            Reads.Add(messageId);
            return TryGetValue(messageId, out var raw) ? RawMessage.Read(raw) : RawMessage.NotFound;
        }
    }
}
