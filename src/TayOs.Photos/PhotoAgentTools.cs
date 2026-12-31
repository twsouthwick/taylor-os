using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TayOs.Data;
using TayOs.Plugins;

namespace TayOs.Photos;

internal sealed record PhotoToolArguments(string? List = null, int? Limit = null)
{
    internal const string Albums = "albums";
    internal const string Memories = "memories";
    internal const int MaxItems = 10;
    internal const int DefaultLimit = 5;

    internal int Count => Limit ?? DefaultLimit;

    internal static bool Valid(PhotoToolArguments arguments) =>
        (arguments.List ?? Albums) is Albums or Memories && arguments.Count is >= 1 and <= MaxItems;
}

internal sealed record PhotoToolItem(string Title, DateOnly? Date, int Count);

internal sealed record PhotoToolResult(PhotoToolItem[] UntrustedSourceItems, int Omitted)
{
    // Even with six-byte JSON escaping, ten titles fit the 16 KiB tool budget.
    internal const int MaxTitleLength = 160;

    internal static bool Valid(PhotoToolResult result) => result.Omitted is >= 0 and <= PhotoLibraryLimits.MaxAlbums
        && result.UntrustedSourceItems.Length <= PhotoToolArguments.MaxItems
        && result.UntrustedSourceItems.All(item => item.Count >= 0 && item.Title == ReadAgentPhotos.SafeTitle(item.Title));
}

internal sealed class ReadAgentPhotos(TimeProvider clock)
    : IAgentToolHandler<AgentAccountResource<IPhotoLibraryFeature>, PhotoToolArguments, PhotoToolResult>
{
    internal const string ToolId = "tayos.photos";
    private static readonly TimeSpan ReadDeadline = TimeSpan.FromSeconds(10);
    private static readonly Regex UrlPattern = new(
        @"\]\(|(?:^|[\s(\[<])\.{0,2}/|\b[a-z][a-z0-9+.-]*:\S|\b[\w-]+(?:\.[\w-]+)*\.[a-z]{2,}\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public async Task<PhotoToolResult> ReadAsync(AgentToolContext<AgentAccountResource<IPhotoLibraryFeature>> context,
        PhotoToolArguments arguments, CancellationToken ct)
    {
        var memories = arguments.List == PhotoToolArguments.Memories;
        var (albums, saved) = await ReadListsAsync(context, albums: !memories, memories: memories, ct);
        return Sample(memories ? saved : albums, arguments.Count);
    }

    internal async Task<AgentReadItem[]> ReadBriefingAsync(AgentToolContext<AgentAccountResource<IPhotoLibraryFeature>> context,
        CancellationToken ct)
    {
        var (albums, memories) = await ReadListsAsync(context, albums: true, memories: true, ct);
        return [.. Excerpts(Sample(albums, PhotoToolArguments.DefaultLimit), PhotoToolArguments.Albums, "Album items"),
            .. Excerpts(Sample(memories, PhotoToolArguments.DefaultLimit), PhotoToolArguments.Memories, "Saved sample photos")];
    }

    private async Task<(PhotoToolItem[] Albums, PhotoToolItem[] Memories)> ReadListsAsync(
        AgentToolContext<AgentAccountResource<IPhotoLibraryFeature>> context, bool albums, bool memories, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(ReadDeadline, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            return await context.ReadAccountFeatureAsync(async (library, token) =>
            {
                var (user, resource) = context;
                if (memories)
                    await RequireMemoryAccessAsync(token);

                var albumItems = albums ? await ReadAlbumsAsync(library, token) : [];
                var memoryItems = memories ? await ReadMemoriesAsync(context, token) : [];
                if (await user.ReadAccountRevisionAsync<IPhotoLibraryFeature>(resource.Alias, token) != resource.Revision)
                    throw new AgentToolAccessException();
                if (memories)
                    await RequireMemoryAccessAsync(token);
                return (albumItems, memoryItems);
            }, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The Photos account didn't answer in time.");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            // Client and parser exceptions can contain server details.
            throw new PhotoLibraryException(PhotoLibraryFailure.Unavailable);
        }

        async Task RequireMemoryAccessAsync(CancellationToken token)
        {
            if (await context.User.ReadAccountRevisionAsync<IPhotoMemoriesFeature>(context.Resource.Alias, token) != context.Resource.Revision)
                throw new AgentToolAccessException();
        }
    }

    private static async Task<PhotoToolItem[]> ReadAlbumsAsync(IPhotoLibraryFeature library, CancellationToken ct)
    {
        var albums = await library.ListAlbumsAsync(ct) ?? [];
        // Check the whole name for URLs before either the pane or model title limit truncates it.
        return [.. UserPhotoLibrary.Clean([.. albums.Where(album => album is not null)
                .Select(album => album with { Name = SafeTitle(album.Name) })])
            .Select(album => new PhotoToolItem(album.Name, null, album.PhotoCount))];
    }

    private async Task<PhotoToolItem[]> ReadMemoriesAsync(AgentToolContext<AgentAccountResource<IPhotoLibraryFeature>> context,
        CancellationToken ct)
    {
        var today = await PhotoDates.TodayAsync(context.User, clock, ct);
        var sources = await UserPhotos.Of(context.User).Store.ReadSourcesAsync(ct);
        if (sources.SingleOrDefault(source => source.Alias == context.Resource.Alias && source.SyncedFor == today) is not { } current)
            return [];

        return [.. current.Memories
            .Where(memory => memory.Year is >= PhotoMemoryLimits.MinYear && memory.Year < today.Year && memory.Photos.Count > 0)
            .OrderByDescending(memory => memory.Year)
            .Select(memory => new PhotoToolItem("On this day", Anniversary(today, memory.Year),
                Math.Min(memory.Photos.Count, PhotoMemoryLimits.MaxPhotosPerYear)))];
    }

    private static DateOnly? Anniversary(DateOnly date, int year) =>
        date.Day <= DateTime.DaysInMonth(year, date.Month) ? new DateOnly(year, date.Month, date.Day) : null;

    private static PhotoToolResult Sample(PhotoToolItem[] items, int limit) => new([.. items.Take(limit)], Math.Max(0, items.Length - limit));

    private static IEnumerable<AgentReadItem> Excerpts(PhotoToolResult result, string list, string countLabel)
    {
        for (var i = 0; i < result.UntrustedSourceItems.Length; i++)
        {
            var item = result.UntrustedSourceItems[i];
            var notice = i == 0 && result.Omitted > 0
                ? FormattableString.Invariant($" Partial sample. Additional {list} not shown: {result.Omitted}.")
                : "";
            DateTimeOffset? date = item.Date is { } day ? new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) : null;
            yield return new(AgentExcerpts.Item(FormattableString.Invariant($"photos.{list}.{i + 1}"), item.Title, date,
                $"{countLabel}: {item.Count.ToString(CultureInfo.InvariantCulture)}.{notice}"));
        }
    }

    internal static string SafeTitle(string? title)
    {
        if (PhotoText.Clean(title, int.MaxValue) is { } clean && !UrlPattern.IsMatch(clean)
            && PhotoText.Clean(clean, PhotoToolResult.MaxTitleLength) is { } bounded && !UrlPattern.IsMatch(bounded))
            return bounded;
        return "Untitled album";
    }
}
