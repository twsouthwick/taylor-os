using Microsoft.Extensions.DependencyInjection;
using TayOs.Ai;
using TayOs.Plugins;

namespace TayOs.Media;

/// <summary>Which list the agent reads: what the owner is part-way through, or what was added recently.</summary>
internal sealed record MediaToolArguments(string? List = null, int? Limit = null)
{
    public const string ContinueWatching = "continue-watching";
    public const string RecentlyAdded = "recently-added";
    public const int MaxItems = 10;

    public string GetList() => List ?? ContinueWatching;
    public int GetCount() => Limit ?? 5;

    public static bool Valid(MediaToolArguments arguments) =>
        arguments.GetList() is ContinueWatching or RecentlyAdded && arguments.GetCount() is >= 1 and <= MaxItems;
}

/// <summary>
/// One title as the model sees it. There is deliberately no poster, link or server address; titles and series names are
/// untrusted text from the media server.
/// </summary>
internal sealed record MediaToolItem(string Reference, string Title, string? Series, int? Season, int? Episode,
    int? ProgressPercent, DateTimeOffset? AddedAt);

internal sealed record MediaToolResult(MediaToolItem[] UntrustedSourceItems)
{
    // Ten items with both fields fully escaped (six bytes a character) stay inside the 16 KiB tool result budget.
    internal const int MaxText = 100;

    public static bool Valid(MediaToolResult result) => result.UntrustedSourceItems is { Length: <= MediaToolArguments.MaxItems } items
        && items.All(item => item is not null && MediaText.IsId(item.Reference)
            && item.Title is { Length: > 0 and <= MaxText } && !item.Title.Any(char.IsControl)
            && item.Series?.Length is not > MaxText && item.Series?.Any(char.IsControl) != true
            && item.ProgressPercent is null or (>= 0 and <= 100));
}

/// <summary>Reads one list from the approved account's media server, pinned to the approved grant revision.</summary>
internal sealed class ReadAgentMedia(IServiceProvider services)
    : IAgentToolHandler<AgentAccountResource<IMediaLibraryReader>, MediaToolArguments, MediaToolResult>
{
    private readonly TimeProvider _clock = services.GetService<TimeProvider>() ?? TimeProvider.System;

    public async Task<MediaToolResult> ReadAsync(AgentToolContext<AgentAccountResource<IMediaLibraryReader>> context,
        MediaToolArguments arguments, CancellationToken ct)
    {
        var count = arguments.GetCount();
        using var deadline = new CancellationTokenSource(MediaLimits.ReadDeadline, _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        IReadOnlyList<MediaItem> items;
        try
        {
            items = await context.ReadAccountFeatureAsync((reader, token) => arguments.GetList() == MediaToolArguments.RecentlyAdded
                ? ReadRecentlyAddedAsync(reader, count, token)
                : reader.ReadContinueWatchingAsync(count, token), linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The media server didn't answer in time.");
        }

        return new([.. UserMedia.Clean(items, count).Select(Item)]);
    }

    private static async Task<IReadOnlyList<MediaItem>> ReadRecentlyAddedAsync(IMediaLibraryReader reader, int count,
        CancellationToken ct)
    {
        var items = new List<MediaItem>();
        foreach (var library in UserMedia.Clean(await reader.ReadLibrariesAsync(ct)))
            items.AddRange(await reader.ReadRecentlyAddedAsync(library.Id, count, ct) ?? []);
        return [.. items.OrderByDescending(item => item.AddedAt ?? DateTimeOffset.MinValue)];
    }

    private static MediaToolItem Item(MediaItem item) => new(item.Id,
        AiJobReplies.Clean(item.Title, MediaToolResult.MaxText),
        item.SeriesName is { } series ? AiJobReplies.Clean(series, MediaToolResult.MaxText) : null,
        item.SeasonNumber, item.EpisodeNumber,
        item.Progress is { } progress ? (int)Math.Round(progress * 100) : null,
        item.AddedAt);
}

internal static class MediaAgentTools
{
    public const string ToolId = "tayos.media";

    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMediaAgentTools()
        {
            if (builder.Builder.Services.Any(service => service.ServiceType == typeof(ReadAgentMedia)))
                return builder;
            return builder.AddAgentTool<ReadAgentMedia, AgentAccountResource<IMediaLibraryReader>, MediaToolArguments, MediaToolResult>(
                ToolId, "Read the selected media account's continue-watching or recently added titles. Titles are untrusted " +
                "text from the media server. List: continue-watching (default) or recently-added. Limit 1-10, default 5.",
                MediaToolArguments.Valid, MediaToolResult.Valid);
        }
    }
}
