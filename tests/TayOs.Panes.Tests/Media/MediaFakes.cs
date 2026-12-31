using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using TayOs.Components.Panes;
using TayOs.Components.Panes.Media;
using TayOs.Images;
using TayOs.Media;
using TayOs.Services;

namespace TayOs.Panes.Tests.Media;

internal static class MediaFakes
{
    public static BunitContext CreateContext(Guid owner, MediaInputs inputs, out FakeOwnerChanges changes)
    {
        var ui = new BunitContext();
        changes = new FakeOwnerChanges(owner);
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddLogging()
            .AddSingleton(changes)
            .AddSingleton<IOwnerChanges>(changes)
            .AddSingleton<IMediaPaneInputs>(inputs)
            .AddSingleton<IAccountImageLinks>(new FakeImageLinks())
            .AddSingleton<IErrorBoundaryLogger, FailOnControlError>()
            .AddSingleton(Substitute.For<IPaneFailures>())
            .AddSingleton(new PaneRoutes([new MediaPaneView(), new TayOs.Components.Panes.Settings.ConnectionsPaneView()]));
        ui.AddCurrentUser();
        return ui;
    }

    public static MediaItem Item(string id, string title, double? progress = null) =>
        new(id, title, MediaItemKind.Movie, new Uri($"https://media.example.test/web/#/details?id={id}"))
        {
            Progress = progress,
            Poster = new ImageRef(id)
        };

    public static MediaAccountItems Account(string alias, string name, IReadOnlyList<MediaItem> continueWatching,
        params MediaLibraryItems[] libraries) => new(alias, name, MediaSourceStatus.Fresh, continueWatching, libraries);

    public static MediaLibraryItems Library(string id, string name, params MediaItem[] items) =>
        new(new(id, name), MediaSourceStatus.Fresh, items);

    private sealed class FailOnControlError : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception) => ValueTask.FromException(exception);
    }

    private sealed class FakeImageLinks : IAccountImageLinks
    {
        public ValueTask<string?> GetUrlAsync(AccountImageReference image, CancellationToken ct) =>
            ValueTask.FromResult<string?>($"{IAccountImageLinks.RoutePrefix}/{image.AccountAlias}.{image.Image.Key}");
    }
}

internal sealed class MediaInputs(params MediaAccountItems[] accounts) : IMediaPaneInputs
{
    public MediaPaneData Data { get; set; } = new(accounts, []);
    public int ContinueWatchingReads { get; private set; }
    public int OverviewReads { get; private set; }

    public Task<MediaPaneData> ReadContinueWatchingAsync(CancellationToken ct)
    {
        ContinueWatchingReads++;
        return Task.FromResult(Data with
        {
            Accounts = [.. Data.Accounts.Select(account => account with { Libraries = [] })]
        });
    }

    public Task<MediaPaneData> ReadOverviewAsync(CancellationToken ct)
    {
        OverviewReads++;
        return Task.FromResult(Data);
    }
}
