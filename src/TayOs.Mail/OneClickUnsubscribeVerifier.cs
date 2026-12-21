using MimeKit;
using MimeKit.Cryptography;

namespace TayOs.Mail;

/// <summary>
/// Verifies one-click unsubscribe with MimeKit's <see cref="DkimVerifier"/>. Logs record only the result status, never
/// message content, headers, addresses or key selectors.
/// </summary>
internal sealed partial class OneClickUnsubscribeVerifier : IOneClickUnsubscribeVerifier
{
    private const int MaxMessageBytes = IOneClickUnsubscribeVerifier.MaxMessageBytes;
    private const int MaxGroups = IOneClickUnsubscribeVerifier.MaxGroups;
    private static readonly TimeSpan Deadline = IOneClickUnsubscribeVerifier.Deadline;

    // Bounds the key lookups for one message; a sender has no reason to add more than a few covering signatures.
    private const int MaxSignatures = 5;

    private readonly IDnsResolver dns;
    private readonly TimeProvider time;
    private readonly ILogger<OneClickUnsubscribeVerifier> logger;

    public OneClickUnsubscribeVerifier(IDkimKeyRecords keys, TimeProvider time, ILogger<OneClickUnsubscribeVerifier> logger)
    {
        dns = new KeyResolver(keys);
        this.time = time;
        this.logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, OneClickUnsubscribeResult>> VerifyCandidatesAsync(IRawMessageFeature messages,
        IEnumerable<OneClickUnsubscribeCandidate> candidates, ProviderRequestCheck authorize, CancellationToken ct)
    {
        var groups = candidates
            .GroupBy(c => c.GroupKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(c => c.ReceivedAt).ThenBy(c => c.MessageId, StringComparer.Ordinal).First())
            .OrderByDescending(c => c.ReceivedAt).ThenBy(c => c.GroupKey, StringComparer.Ordinal)
            .ToList();
        var results = groups.ToDictionary(g => g.GroupKey, _ => OneClickUnsubscribeResult.NotChecked, StringComparer.Ordinal);

        using var deadline = new CancellationTokenSource(Deadline, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            foreach (var group in groups.Take(MaxGroups))
            {
                try
                {
                    results[group.GroupKey] = await VerifyMessageAsync(messages, group.MessageId, authorize, linked.Token);
                }
                catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.Throttled)
                {
                    LogBatchStopped(logger, ex.Failure);
                    break;
                }
                catch (AccountProviderException ex) when (ex.Failure != AccountProviderFailure.ReconnectRequired)
                {
                    LogResult(logger, OneClickUnsubscribeStatus.NotChecked);
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            LogDeadline(logger);
        }
        return results;
    }

    private async Task<OneClickUnsubscribeResult> VerifyMessageAsync(IRawMessageFeature messages, string messageId,
        ProviderRequestCheck authorize, CancellationToken ct)
    {
        var raw = await messages.ReadAsync(messageId, MaxMessageBytes, authorize, ct);
        return raw.Status switch
        {
            RawMessageStatus.Read => await VerifyAsync(raw.Content, ct),
            RawMessageStatus.TooLarge => Log(OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.TooLarge)),
            _ => Log(OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.MessageGone))
        };
    }

    public async Task<OneClickUnsubscribeResult> VerifyAsync(ReadOnlyMemory<byte> raw, CancellationToken ct) =>
        Log(await CheckAsync(raw, ct));

    private async Task<OneClickUnsubscribeResult> CheckAsync(ReadOnlyMemory<byte> raw, CancellationToken ct)
    {
        if (raw.Length > MaxMessageBytes)
        {
            return OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.TooLarge);
        }

        MimeMessage message;
        try
        {
            using var stream = new MemoryStream(raw.ToArray(), writable: false);
            message = await MimeMessage.LoadAsync(stream, ct);
        }
        catch (FormatException)
        {
            return OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.NoOneClickHeaders);
        }

        if (!OneClickUnsubscribeHeaders.HasOneClickHeaders(message.Headers, out var list))
        {
            return OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.NoOneClickHeaders);
        }
        if (OneClickUnsubscribeHeaders.ReadEndpoint(list) is not { } endpoint)
        {
            return OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.UnsupportedEndpoint);
        }

        var signatures = message.Headers.Where(h => h.Id == HeaderId.DkimSignature).ToList();
        if (signatures.Count == 0)
        {
            return OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.NotSigned);
        }
        var covering = signatures.Select(h => (Header: h, Tags: Tags(h.Value)))
            .Where(s => s.Tags is not null && CoversOneClickHeaders(s.Tags))
            .ToList();
        if (covering.Count == 0)
        {
            return OneClickUnsubscribeResult.Unavailable(OneClickUnsubscribeStatus.HeadersNotSigned);
        }

        var verifier = new DkimVerifier(dns) { MinimumRsaKeyLength = 1024 };
        verifier.Disable(DkimSignatureAlgorithm.RsaSha1);
        verifier.Enable(DkimSignatureAlgorithm.RsaSha256);
        verifier.Enable(DkimSignatureAlgorithm.Ed25519Sha256);
        var keyLookupFailed = false;
        foreach (var (header, tags) in covering.Where(s => IsAcceptable(s.Tags!)).Take(MaxSignatures))
        {
            var result = await verifier.VerifyAsync(message, header, ct);
            if (result.Status == DkimSignatureStatus.Pass && result.BodyLengthLimit is null
                && result.SignatureAlgorithm is DkimSignatureAlgorithm.RsaSha256 or DkimSignatureAlgorithm.Ed25519Sha256
                && result.Domain is { Length: > 0 } domain)
            {
                return new(OneClickUnsubscribeStatus.Available, endpoint, domain.TrimEnd('.').ToLowerInvariant());
            }
            keyLookupFailed |= result.Status == DkimSignatureStatus.TempError;
        }
        return OneClickUnsubscribeResult.Unavailable(keyLookupFailed
            ? OneClickUnsubscribeStatus.KeyLookupFailed : OneClickUnsubscribeStatus.SignatureInvalid);
    }

    private static bool CoversOneClickHeaders(Dictionary<string, string> tags)
    {
        if (!tags.TryGetValue("h", out var signed))
        {
            return false;
        }
        var names = signed.Split(':', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names.Contains(OneClickUnsubscribeHeaders.List, StringComparer.OrdinalIgnoreCase)
            && names.Contains(OneClickUnsubscribeHeaders.Post, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsAcceptable(Dictionary<string, string> tags) =>
        !tags.ContainsKey("l")
        && tags.TryGetValue("a", out var algorithm)
        && algorithm.ToLowerInvariant() is "rsa-sha256" or "ed25519-sha256";

    // RFC 6376 tag=value list. Whitespace inside values is folding and is removed. Null when malformed or a tag repeats.
    private static Dictionary<string, string>? Tags(string value)
    {
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in value.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                continue;
            }
            var equals = part.IndexOf('=');
            if (equals <= 0)
            {
                return null;
            }
            var name = part[..equals].Trim();
            var tagValue = string.Concat(part[(equals + 1)..].Where(c => !char.IsWhiteSpace(c)));
            if (name.Length == 0 || !tags.TryAdd(name, tagValue))
            {
                return null;
            }
        }
        return tags;
    }

    private OneClickUnsubscribeResult Log(OneClickUnsubscribeResult result)
    {
        LogResult(logger, result.Status);
        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "One-click unsubscribe check: {Status}.")]
    private static partial void LogResult(ILogger logger, OneClickUnsubscribeStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "One-click unsubscribe checks stopped: {Failure}.")]
    private static partial void LogBatchStopped(ILogger logger, AccountProviderFailure failure);

    [LoggerMessage(Level = LogLevel.Information, Message = "One-click unsubscribe checks stopped at the deadline.")]
    private static partial void LogDeadline(ILogger logger);

    // Adapts the key lookup to MimeKit. An exception is a failed lookup, never a verification error; cancellation propagates.
    private sealed class KeyResolver(IDkimKeyRecords keys) : IDnsResolver
    {
        public DnsTxtResponse QueryTxt(string domain, CancellationToken cancellationToken = default) =>
            QueryTxtAsync(domain, cancellationToken).GetAwaiter().GetResult();

        public async Task<DnsTxtResponse> QueryTxtAsync(string domain, CancellationToken cancellationToken = default)
        {
            try
            {
                var lookup = await keys.QueryTxtAsync(domain, cancellationToken);
                return lookup.Status switch
                {
                    DkimKeyLookupStatus.Found => new DnsTxtResponse(lookup.Records),
                    DkimKeyLookupStatus.NotFound => new DnsTxtResponse(DnsQueryStatus.NonExistentDomain),
                    _ => new DnsTxtResponse(DnsQueryStatus.TemporaryFailure)
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return new DnsTxtResponse(DnsQueryStatus.TemporaryFailure);
            }
        }
    }
}
