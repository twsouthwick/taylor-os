using System.Text.Json;
using Microsoft.Extensions.AI;
using TayOs.Accounts;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Mail.Tests;

/// <summary>Moves confirmed messages with scripted results, authorizing each send as a provider would.</summary>
internal sealed class ScriptedMover : IMailMoveFeature
{
    private readonly List<(string MessageId, string DestinationId)> _sent = [];

    public Dictionary<string, CleanupWriteResult> Results { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs before each message is authorized, to change state while the run is under way.</summary>
    public Action<string>? BeforeAuthorize { get; set; }

    /// <summary>Thrown instead of authorizing, as when the access token can't be renewed.</summary>
    public Exception? RenewalFailure { get; set; }

    /// <summary>Authorizes again as a retry after a rejected token, before sending.</summary>
    public bool RejectFirstToken { get; set; }

    /// <summary>Runs between a rejected token and the retry's authorization, as during a token renewal.</summary>
    public Action? BeforeRetry { get; set; }

    public IReadOnlyList<(string MessageId, string DestinationId)> Sent => _sent;

    public async Task<CleanupWriteResult?> MoveAsync(string messageId, string destinationId,
        Func<bool, CancellationToken, Task<bool>> authorize, CancellationToken ct)
    {
        if (RenewalFailure is not null)
            throw RenewalFailure;
        BeforeAuthorize?.Invoke(messageId);
        if (!await authorize(false, ct))
            return null;
        if (RejectFirstToken)
        {
            BeforeRetry?.Invoke();
            if (!await authorize(true, ct))
                return null;
        }
        _sent.Add((messageId, destinationId));
        return Results.GetValueOrDefault(messageId, CleanupWriteResult.Moved);
    }
}

/// <summary>Verifies scripted groups after running the caller's check before each raw read.</summary>
internal sealed class ScriptedVerifier(Func<OneClickUnsubscribeCandidate, OneClickUnsubscribeResult> verify) : IOneClickUnsubscribeVerifier
{
    public Action? BeforeRead { get; set; }

    public async Task<IReadOnlyDictionary<string, OneClickUnsubscribeResult>> VerifyCandidatesAsync(IRawMessageFeature messages,
        IEnumerable<OneClickUnsubscribeCandidate> candidates, ProviderRequestCheck authorize, CancellationToken ct)
    {
        var results = new Dictionary<string, OneClickUnsubscribeResult>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            BeforeRead?.Invoke();
            await authorize(ct);
            results[candidate.GroupKey] = verify(candidate);
        }
        return results;
    }

    public Task<OneClickUnsubscribeResult> VerifyAsync(ReadOnlyMemory<byte> raw, CancellationToken ct) =>
        throw new NotSupportedException();
}

/// <summary>Records each unsubscribe request instead of sending it.</summary>
internal sealed class RecordingUnsubscribeSender(Func<CancellationToken, Task<CleanupUnsubscribeOutcome>>? send = null)
    : IOneClickUnsubscribeSender
{
    private readonly List<Uri> _sent = [];

    public IReadOnlyList<Uri> Sent => _sent;

    public async Task<CleanupUnsubscribeOutcome> SendAsync(Uri endpoint, CancellationToken ct)
    {
        _sent.Add(endpoint);
        return send is null ? CleanupUnsubscribeOutcome.Succeeded : await send(ct);
    }
}

/// <summary>
/// Stands in for Copilot in an agentic cleanup turn: <see cref="Turn"/> may call the turn's tools as the model would, and
/// its text becomes the JSON reply. A reply set with <see cref="RawReply"/> is returned unchanged.
/// </summary>
internal sealed class ToolCallingChatClient(Func<ToolCallingChatClient, CancellationToken, Task<string>> turn) : IChatClient
{
    private ChatOptions? _options;

    public Func<ToolCallingChatClient, CancellationToken, Task<string>> Turn { get; set; } = turn;
    public string? RawReply { get; set; }
    public List<(string Prompt, ChatOptions Options)> Runs { get; } = [];

    public string Prompt => Runs[^1].Prompt;

    /// <summary>Calls one of the current turn's tools with JSON arguments and returns its text result.</summary>
    public async Task<string> InvokeAsync(string tool, object arguments, CancellationToken ct)
    {
        var function = (AIFunction)_options!.Tools!.Single(t => t.Name == tool);
        var element = JsonSerializer.SerializeToElement(arguments);
        var result = await function.InvokeAsync(
            new AIFunctionArguments(element.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value)), ct);
        return result is JsonElement { ValueKind: JsonValueKind.String } text ? text.GetString()! : result?.ToString() ?? "";
    }

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        _options = options!;
        Runs.Add((Assert.Single(messages).Text, options!));
        var reply = RawReply ?? JsonSerializer.Serialize(new { reply = await Turn(this, cancellationToken) });
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, reply));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}

internal static class CleanupJobs
{
    public static readonly DashboardJobPayload Payload = new("mail", "Clean up", null);

    public static void AssertNoEndpoint(IEnumerable<TabSummary> summaries, string? message = null)
    {
        var text = JsonSerializer.Serialize(summaries) + message;
        Assert.DoesNotContain("lists.example.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", text, StringComparison.Ordinal);
    }
}
