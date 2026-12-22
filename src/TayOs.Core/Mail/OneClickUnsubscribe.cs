namespace TayOs.Mail;

/// <summary>Whether a message offers verified RFC 8058 one-click unsubscribe, or why it doesn't.</summary>
public enum OneClickUnsubscribeStatus
{
    /// <summary>The message wasn't checked, for example because the preview's limit or deadline was reached.</summary>
    NotChecked,
    Available,

    /// <summary>The message doesn't have exactly one <c>List-Unsubscribe</c> and one one-click <c>List-Unsubscribe-Post</c>.</summary>
    NoOneClickHeaders,

    /// <summary><c>List-Unsubscribe</c> doesn't have exactly one public HTTPS address on the default port.</summary>
    UnsupportedEndpoint,
    NotSigned,

    /// <summary>No DKIM signature covers both <c>List-Unsubscribe</c> and <c>List-Unsubscribe-Post</c>.</summary>
    HeadersNotSigned,
    SignatureInvalid,
    KeyLookupFailed,
    TooLarge,
    MessageGone
}

/// <summary>
/// The result of checking one message. <see cref="Endpoint"/> and <see cref="SigningDomain"/> are set only when
/// <see cref="Status"/> is <see cref="OneClickUnsubscribeStatus.Available"/>. The endpoint is sender data; don't log it.
/// </summary>
public sealed record OneClickUnsubscribeResult(OneClickUnsubscribeStatus Status, Uri? Endpoint = null, string? SigningDomain = null)
{
    public static OneClickUnsubscribeResult NotChecked { get; } = new(OneClickUnsubscribeStatus.NotChecked);

    public static OneClickUnsubscribeResult Unavailable(OneClickUnsubscribeStatus reason) => new(reason);

    public override string ToString() => $"{nameof(OneClickUnsubscribeResult)} {{ {Status} }}";
}

/// <summary>A sender group's message that might offer one-click unsubscribe.</summary>
public sealed record OneClickUnsubscribeCandidate(string GroupKey, string MessageId, DateTimeOffset ReceivedAt);

/// <summary>
/// Checks that a message offers RFC 8058 one-click unsubscribe: it has the one-click headers and a valid DKIM signature
/// (rsa-sha256 of at least 1,024 bits or ed25519-sha256, without a body length limit) covers both of them.
/// </summary>
public interface IOneClickUnsubscribeVerifier
{
    /// <summary>The largest raw message read for a check.</summary>
    const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>The most sender groups checked for one preview.</summary>
    const int MaxGroups = 20;

    /// <summary>The overall time allowed for checking one preview's groups.</summary>
    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Checks the newest message of each sender group, sequentially, for at most <see cref="MaxGroups"/> groups and within
    /// <see cref="Deadline"/>. Groups past either limit are <see cref="OneClickUnsubscribeStatus.NotChecked"/>, as is a group
    /// whose read failed transiently; throttling stops the batch. <paramref name="authorize"/> runs before every provider
    /// request and can stop the batch by throwing. A reconnect failure is thrown.
    /// </summary>
    Task<IReadOnlyDictionary<string, OneClickUnsubscribeResult>> VerifyCandidatesAsync(IRawMessageFeature messages,
        IEnumerable<OneClickUnsubscribeCandidate> candidates, ProviderRequestCheck authorize, CancellationToken ct);

    /// <summary>Checks one raw MIME message. The bytes are held only for the check.</summary>
    Task<OneClickUnsubscribeResult> VerifyAsync(ReadOnlyMemory<byte> raw, CancellationToken ct);
}

public enum DkimKeyLookupStatus { Found, NotFound, Failed }

/// <summary>The <c>TXT</c> records found for a DKIM key name. Each record's character-strings are already joined.</summary>
public sealed record DkimKeyLookup(DkimKeyLookupStatus Status, IReadOnlyList<string> Records)
{
    public static DkimKeyLookup NotFound { get; } = new(DkimKeyLookupStatus.NotFound, []);
    public static DkimKeyLookup Failed { get; } = new(DkimKeyLookupStatus.Failed, []);
}

/// <summary>
/// Looks up DKIM key records (<c>&lt;selector&gt;._domainkey.&lt;domain&gt;</c>) through the host's resolver. An exception
/// counts as a failed lookup.
/// </summary>
public interface IDkimKeyRecords
{
    Task<DkimKeyLookup> QueryTxtAsync(string name, CancellationToken ct);
}

/// <summary>
/// Sends one approved RFC 8058 one-click unsubscribe request: a form POST of <c>List-Unsubscribe=One-Click</c> to a public
/// HTTPS host on the default port, without credentials, cookies or redirects. Only the response status is used.
/// </summary>
public interface IOneClickUnsubscribeSender
{
    /// <summary>The named <c>HttpClient</c> the sender uses.</summary>
    const string HttpClientName = "TayOs.Mail.OneClickUnsubscribe";

    /// <summary>
    /// Returns <see cref="CleanupUnsubscribeOutcome.Succeeded"/> for a 2xx response, <see cref="CleanupUnsubscribeOutcome.Blocked"/>
    /// when the destination isn't public, <see cref="CleanupUnsubscribeOutcome.Attempting"/> (unknown) for 408, 5xx or a
    /// transport failure, and <see cref="CleanupUnsubscribeOutcome.Failed"/> otherwise. Caller cancellation propagates.
    /// </summary>
    Task<CleanupUnsubscribeOutcome> SendAsync(Uri endpoint, CancellationToken ct);
}
