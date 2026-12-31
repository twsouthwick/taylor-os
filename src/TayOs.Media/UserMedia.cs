using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Media;

/// <summary>Sets <c>user.Media</c> for the opened user.</summary>
internal sealed class MediaUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        context.Host.Features.Set<IUserMedia>(new UserMedia(context.Host,
            context.Services.GetService<TimeProvider>() ?? TimeProvider.System));
        context.Host.SetAccountAgentToolScope<IMediaLibraryReader>("Media", "Media account",
            "Connect a media server with Read media access in Accounts.");
        return next();
    }
}

internal sealed class UserMedia(ITayOsUser user, TimeProvider clock) : IUserMedia
{
    public Task<IReadOnlyList<MediaAccountItems>> ReadContinueWatchingAsync(CancellationToken ct) => ReadAsync(false, ct);

    public Task<IReadOnlyList<MediaAccountItems>> ReadOverviewAsync(CancellationToken ct) => ReadAsync(true, ct);

    private async Task<IReadOnlyList<MediaAccountItems>> ReadAsync(bool libraries, CancellationToken ct)
    {
        var accounts = (await user.ReadAccountsAsync(ct))
            .Select(account => (Account: account, Reader: account.Features.Get<IMediaLibraryReader>()))
            .Where(source => source.Reader is not null)
            .OrderBy(source => source.Account.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(source => source.Account.Alias, StringComparer.Ordinal)
            .ToArray();
        if (accounts.Length == 0)
            return [];

        // One deadline covers the whole read, so a slow server can't hold the pane or Today open.
        using var deadline = new CancellationTokenSource(MediaLimits.ReadDeadline, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var reads = accounts.Select(source => ReadAccountAsync(source.Account, source.Reader!, libraries, linked.Token, ct));
        return await Task.WhenAll(reads);
    }

    private static async Task<MediaAccountItems> ReadAccountAsync(IConnectedAccount account, IMediaLibraryReader reader,
        bool readLibraries, CancellationToken deadline, CancellationToken ct)
    {
        var name = MediaText.Clean(account.DisplayName, MediaLimits.MaxTextLength) ?? account.Alias;
        var (status, continueWatching) = await ReadAsync(
            () => reader.ReadContinueWatchingAsync(MediaLimits.ContinueWatching, deadline), deadline, ct);
        if (status == MediaSourceStatus.Reconnect || !readLibraries)
            return new(account.Alias, name, status, Clean(continueWatching, MediaLimits.ContinueWatching), []);

        var (librariesStatus, libraries) = await ReadAsync(() => reader.ReadLibrariesAsync(deadline), deadline, ct);
        if (librariesStatus == MediaSourceStatus.Reconnect)
            status = librariesStatus;
        else if (status == MediaSourceStatus.Fresh)
            status = librariesStatus;

        var shelves = new List<MediaLibraryItems>();
        foreach (var library in Clean(libraries))
        {
            var (libraryStatus, items) = await ReadAsync(
                () => reader.ReadRecentlyAddedAsync(library.Id, MediaLimits.RecentlyAdded, deadline), deadline, ct);
            if (libraryStatus == MediaSourceStatus.Reconnect)
            {
                // A rejected sign-in affects the whole account, so its other libraries aren't read.
                status = MediaSourceStatus.Reconnect;
                break;
            }
            shelves.Add(new(library, libraryStatus, Clean(items, MediaLimits.RecentlyAdded)));
        }
        return new(account.Alias, name, status, Clean(continueWatching, MediaLimits.ContinueWatching), shelves);
    }

    private static async Task<(MediaSourceStatus Status, IReadOnlyList<T> Items)> ReadAsync<T>(
        Func<Task<IReadOnlyList<T>>> read, CancellationToken deadline, CancellationToken ct)
    {
        if (deadline.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            return (MediaSourceStatus.Unavailable, []);
        }
        try
        {
            return (MediaSourceStatus.Fresh, await read() ?? []);
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            return (MediaSourceStatus.Reconnect, []);
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Provider exceptions can carry response data, so only the outcome is kept.
            return (MediaSourceStatus.Unavailable, []);
        }
    }

    internal static MediaLibrary[] Clean(IReadOnlyList<MediaLibrary> libraries) =>
        [.. libraries.Where(library => MediaText.IsId(library.Id))
            .Select(library => library with { Name = MediaText.Clean(library.Name, MediaLimits.MaxTextLength) ?? "Library" })
            .DistinctBy(library => library.Id, StringComparer.Ordinal)
            .Take(MediaLimits.MaxLibraries)];

    internal static MediaItem[] Clean(IReadOnlyList<MediaItem> items, int limit) =>
        [.. items.Where(item => MediaText.IsId(item.Id) && item.OpenUrl is { IsAbsoluteUri: true, Scheme: "http" or "https" })
            .Select(item => item with
            {
                Title = MediaText.Clean(item.Title, MediaLimits.MaxTextLength) ?? "Untitled",
                Subtitle = MediaText.Clean(item.Subtitle, MediaLimits.MaxTextLength),
                SeriesName = MediaText.Clean(item.SeriesName, MediaLimits.MaxTextLength),
                Progress = item.Progress is { } progress && double.IsFinite(progress) && progress > 0
                    ? Math.Min(progress, 1) : null
            })
            .DistinctBy(item => item.Id, StringComparer.Ordinal)
            .Take(limit)];
}

internal static class MediaText
{
    public static bool IsId(string? id) =>
        id is { Length: > 0 and <= MediaLimits.MaxIdLength } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Drops control and format characters and trims to <paramref name="max"/> characters. Empty text is null.</summary>
    public static string? Clean(string? text, int max)
    {
        if (text is null)
            return null;
        var clean = new string([.. text.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)]).Trim();
        if (clean.Length > max)
            clean = clean[..(char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max)].TrimEnd();
        return clean.Length == 0 ? null : clean;
    }
}
