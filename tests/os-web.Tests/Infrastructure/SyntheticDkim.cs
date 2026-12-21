using System.Security.Cryptography;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Security;
using Xunit;

namespace TayOs.Tests.Infrastructure;

/// <summary>
/// Synthetic mail signed in-test with a generated DKIM key, its key records and a raw-message feature that serves it. No
/// real DNS or mailbox is used.
/// </summary>
internal static class SyntheticDkim
{
    internal const string Domain = "news.example.test";
    internal const string Selector = "s1";
    internal const string Endpoint = "https://lists.example.test/u/synthetic?ref=encoded%2Bvalue";
    internal static readonly string[] BothHeaders = ["From", "Subject", "List-Unsubscribe", "List-Unsubscribe-Post"];
    internal static readonly RSA Key = RSA.Create(2048);

    internal static MimeMessage Message(string list = $"<mailto:u@example.test>, <{Endpoint}>",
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

    internal static byte[] Signed(string[]? headers = null, string list = $"<mailto:u@example.test>, <{Endpoint}>",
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

    internal static byte[] Serialize(MimeMessage message)
    {
        using var stream = new MemoryStream();
        message.WriteTo(stream);
        return stream.ToArray();
    }

    internal sealed class KeyRecords : IDkimKeyRecords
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

    internal sealed class RawMessages : Dictionary<string, byte[]>, IRawMessageFeature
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
