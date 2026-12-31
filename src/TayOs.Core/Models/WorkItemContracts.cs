using System.Text.Json;
using System.Text.Json.Serialization;
using TayOs.Cards;

namespace TayOs.Models;

public sealed record JobLogEntry(DateTimeOffset Timestamp, int Attempt, string Level, string Message);

public enum WorkItemStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled,
    Reconnect
}

/// <summary>
/// The kind of a queued job: an open value with a stable, case-sensitive name that is stored as text. Well-known kinds sit
/// next to their contracts, such as the mail kinds in <c>TayOs.Mail</c>; a module defines its own. The default value is
/// <see cref="AnalyzeDashboard"/>.
/// </summary>
[JsonConverter(typeof(JobKindJsonConverter))]
public readonly struct JobKind : IEquatable<JobKind>
{
    /// <summary>The longest name the jobs table stores.</summary>
    public const int MaxLength = 32;

    private const string DefaultName = "AnalyzeDashboard";
    private readonly string? _name;

    public JobKind(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > MaxLength || name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
        {
            throw new ArgumentException(
                $"A job kind name has at most {MaxLength} ASCII letters, digits, dots, dashes or underscores.", nameof(name));
        }
        _name = name;
    }

    public string Name => _name ?? DefaultName;

    /// <summary>The synthetic dashboard analysis, which uses only sample data.</summary>
    public static JobKind AnalyzeDashboard => default;

    /// <summary>Whether this is one of <paramref name="kinds"/>. Kinds aren't constants, so use this instead of a pattern.</summary>
    public bool IsAnyOf(params ReadOnlySpan<JobKind> kinds)
    {
        foreach (var kind in kinds)
        {
            if (Equals(kind))
            {
                return true;
            }
        }
        return false;
    }

    public bool Equals(JobKind other) => string.Equals(Name, other.Name, StringComparison.Ordinal);
    public override bool Equals(object? obj) => obj is JobKind other && Equals(other);
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name);
    public override string ToString() => Name;

    public static bool operator ==(JobKind left, JobKind right) => left.Equals(right);
    public static bool operator !=(JobKind left, JobKind right) => !left.Equals(right);
}

internal sealed class JobKindJsonConverter : JsonConverter<JobKind>
{
    public override JobKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetString() ?? throw new JsonException("A job kind is a string."));

    public override void Write(Utf8JsonWriter writer, JobKind value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Name);
}

/// <summary>
/// One turn of a cleanup chat: what the owner asked this time and, oldest first, what they asked earlier in the same
/// chat. Each turn runs as its own job; the agent's earlier replies are never sent back to it.
/// </summary>
public sealed record CleanupChatTurn(string Message, IReadOnlyList<string>? History = null)
{
    public const int MaxMessageLength = 1000;
    public const int MaxHistory = 5;

    /// <summary>Whether the turn fits the limits the queue enforces before it is saved.</summary>
    public bool IsValid => IsValidText(Message) && (History is null || History.Count <= MaxHistory && History.All(IsValidText));

    private static bool IsValidText(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= MaxMessageLength;
}

// TabSummary and RecommendationItem are serialized into the persisted Jobs.Result JSON, so their
// shapes are stored-data contracts as well as dashboard contracts.
public record TabSummary(
    string Id,
    string Title,
    string Value,
    string? Description = null,
    string Source = "dashboard");

public record RecommendationItem(
    string Id,
    string Title,
    string Description,
    int Priority = 0,
    string Source = "dashboard")
{
    /// <summary>
    /// Optional Adaptive Card JSON shown in place of <see cref="Title"/> and <see cref="Description"/>, which stay the
    /// fallback when the card is missing or fails validation. Set it with <see cref="WithCard"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CardJson { get; init; }

    /// <summary>The account images <see cref="CardJson"/>'s slots show. Only <see cref="WithCard"/> sets them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonInclude]
    public CardImages? CardImages { get; private init; }

    /// <summary>A copy of this recommendation that shows <paramref name="card"/>, built with <see cref="Card.Create"/>.</summary>
    public RecommendationItem WithCard(Card card)
    {
        var saved = CardWriter.Save(card);
        return this with { CardJson = saved.Json, CardImages = saved.Images };
    }
}

public sealed record TabWorkRequest(
    string Id,
    string Source,
    string Title,
    string? Description = null,
    string? Detail = null,
    JobKind Kind = default,
    string? ConnectionAlias = null,
    Guid? PreviewJobId = null,
    string? MessageId = null,
    bool Thread = false,
    string? ConfirmationDigest = null)
{
    /// <summary>
    /// The due time of the schedule slot a scheduled request fills. A kind registered with
    /// <c>JobCoalescing.SameKindOrFinishedSinceDue</c> acknowledges it as a job that finished after this time.
    /// </summary>
    public DateTimeOffset? ScheduledDueBeforeUtc { get; init; }

    /// <summary>Typed input for the requested kind; only the payload built by its job registration is saved.</summary>
    [JsonIgnore]
    public object? Input { get; init; }
}

// A dashboard projection of a persisted Job; it is not stored itself.
public sealed record WorkItemProgress(
    string Id,
    string Source,
    string Title,
    WorkItemStatus Status,
    int PercentComplete,
    string Message,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<TabSummary> Summaries,
    IReadOnlyList<RecommendationItem> Recommendations,
    JobKind Kind = default,
    string? ConnectionAlias = null,
    bool CancelRequested = false,
    bool ReplaySafe = false,
    int SuccessfulSteps = 0,
    int FailedSteps = 0)
{
    /// <summary>The job result's optional Adaptive Card JSON, shown in place of <see cref="Summaries"/> when it passes validation.</summary>
    public string? ResultCardJson { get; init; }

    /// <summary>The account images <see cref="ResultCardJson"/>'s slots show, bound to that exact JSON.</summary>
    public CardImages? ResultCardImages { get; init; }

    public DateTimeOffset? CalendarPreviewExpires { get; init; }
    public Guid? ConfirmedCalendarPreviewId { get; init; }
    public string? ErrorCode { get; init; }

    /// <summary>Optional public-safe progress metadata projected by the kind's registration, not the raw job result.</summary>
    [JsonIgnore]
    public IWorkItemProgressDetail? Detail { get; init; }

    /// <summary>
    /// The work this job repeats, when its owner registered it so that a newer job of the same kind (and, for per-account
    /// work, the same connection) replaces an older one, such as a refresh. A later finished job with the same scope
    /// supersedes this one's failure. Null when each job is its own work.
    /// </summary>
    public string? RepeatScope { get; init; }

    /// <summary>Where the job's owner shows this job, registered by its owner. Null when Queue is the only place to see it.</summary>
    [JsonIgnore]
    public WorkItemView? View { get; init; }

    public string StatusLabel => Status switch
    {
        WorkItemStatus.Queued => "Queued",
        WorkItemStatus.Running => "Running",
        WorkItemStatus.Completed => "Completed",
        WorkItemStatus.Failed => "Failed",
        _ => Status.ToString()
    };

    public bool IsTerminal => Status is not (WorkItemStatus.Queued or WorkItemStatus.Running);
    public bool CanCancel => !IsTerminal && !CancelRequested;
    public bool CanRetry => ReplaySafe && Status is WorkItemStatus.Failed or WorkItemStatus.Reconnect;
}

public interface IWorkItemProgressDetail;

/// <summary>
/// A pane that shows one job, such as a run's detail. <paramref name="Label"/> names the action that opens it and starts its accessible name, and
/// <paramref name="Place"/> names the pane for screen readers.
/// </summary>
public sealed record WorkItemView(string Label, string Place, string PaneId, string? Section = null, string? ItemId = null);
