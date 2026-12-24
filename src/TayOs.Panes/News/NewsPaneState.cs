using System.Security.Claims;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

/// <summary>
/// The News pane's data and commands: subscriptions, the saved digest, credentials, supported publishers and the refresh
/// job. Components render this state and call its commands; every command runs one at a time for the signed-in owner.
/// </summary>
public sealed class NewsPaneState(
    INewsSubscriptionStore subscriptions,
    INewsCredentialSettings credentials,
    INewsPublisherSettings publishers,
    IAgentOrchestratorService orchestrator,
    INewsDigestRuns digestRuns,
    IPaneFailures failures,
    ILogger logger) : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private IReadOnlyList<WorkItemProgress> _workItems = [];
    private string? _refreshFingerprint;

    public Guid? Owner { get; private set; }
    public IReadOnlyList<NewsSubscriptionView>? Feeds { get; private set; }
    public IReadOnlyList<NewsDigestEntry>? Digest { get; private set; }
    public IReadOnlyList<NewsCredentialView> Credentials { get; private set; } = [];
    public IReadOnlyList<NewsPublisherView> Publishers { get; private set; } = [];
    public IReadOnlyList<NewsOpmlListView> OpmlLists { get; private set; } = [];
    public NewsImportPreview? Preview { get; private set; }
    public string? Status { get; private set; }
    public string? Error { get; private set; }
    internal string? SetupResult { get; private set; }
    public bool Busy { get; private set; }

    /// <summary>The feed being edited or confirmed for removal.</summary>
    public Guid? Editing { get; private set; }
    public Guid? Removing { get; private set; }

    /// <summary>The owner-added publisher being edited or confirmed for removal.</summary>
    public string? EditingPublisher { get; private set; }
    public string? RemovingPublisher { get; private set; }
    public bool CanAddPublishers => publishers.CanAddPublishers;
    public int PublisherFormKey { get; private set; }

    /// <summary>The followed OPML list awaiting unfollow confirmation.</summary>
    public Guid? Unfollowing { get; private set; }

    /// <summary>The open credential form: its feed (none for a new private feed) and use.</summary>
    public Guid? CredentialSubscription { get; private set; }
    public NewsCredentialUse? CredentialUse { get; private set; }
    public string CredentialTarget { get; private set; } = "";
    public bool CredentialTargetLocked { get; private set; }
    public NewsCredentialScheme CredentialScheme { get; private set; }

    /// <summary>Change to reset a form's typed values, such as a password or the feed URL.</summary>
    public int CredentialFormKey { get; private set; }
    public int AddFormKey { get; private set; }
    public int OpmlFormKey { get; private set; }
    public int FileInputKey { get; private set; }

    private IEnumerable<WorkItemProgress> RefreshJobs => _workItems.Where(job => job.Kind == NewsJobKinds.RefreshNews);
    public WorkItemProgress? ActiveRefresh => RefreshJobs.FirstOrDefault(job => !job.IsTerminal);
    public WorkItemProgress? LatestRefresh => RefreshJobs.MaxBy(job => job.UpdatedAt);
    public WorkItemProgress? LatestDigest => _workItems.Where(job => job.Kind == NewsJobKinds.DigestNews)
        .MaxBy(job => job.UpdatedAt);

    public bool CanRefresh => !Busy && ActiveRefresh is null && Feeds is not null
        && (Feeds.Any(feed => !feed.IsPaused && !feed.FeedSignInRequired) || OpmlLists.Count != 0);

    /// <summary>The title of the followed OPML list that added this feed, if any.</summary>
    public string? ListTitle(NewsSubscriptionView feed) => feed.OpmlListId is { } id
        ? OpmlLists.FirstOrDefault(list => list.Id == id)?.Title ?? "a followed OPML list" : null;

    public async Task InitializeAsync(ClaimsPrincipal user, IReadOnlyList<WorkItemProgress> workItems)
    {
        _workItems = workItems;
        Owner = OwnerIdentity.GetOwnerId(user);
        if (Owner is null)
        {
            Error = "Sign in to manage subscriptions.";
            return;
        }
        await RunAsync(ReloadAsync);
    }

    /// <summary>Reloads after a refresh job changes state, keeping the current notice.</summary>
    public async Task SyncJobsAsync(IReadOnlyList<WorkItemProgress> workItems)
    {
        _workItems = workItems;
        if (Feeds is not null && _refreshFingerprint != RefreshFingerprint())
        {
            await RunAsync(ReloadAsync, preserveNotice: true);
        }
    }

    public Task RetryLoadAsync() => RunAsync(ReloadAsync);

    /// <summary>Reloads after saved News changes, keeping the current notice. Skipped while a command runs.</summary>
    public Task ReloadChangedAsync() => RunAsync(ReloadAsync, preserveNotice: true);

    public NewsCredentialView? FindCredential(Guid subscription, NewsCredentialUse use) =>
        Credentials.FirstOrDefault(access => access.SubscriptionId == subscription && access.Use == use);

    public bool AllowsArticleText(NewsDigestEntry entry) =>
        FindCredential(entry.SubscriptionId, NewsCredentialUse.Article) is
            { Status: NewsCredentialStatus.Connected, AllowRemoteArticleText: true } access
        && access.Origin == entry.ArticleCredentialOrigin;

    /// <summary>Opens the access area when it needs attention or holds the form the user just opened.</summary>
    public bool ShowAccess(NewsSubscriptionView feed) =>
        feed.FeedSignInRequired
        || (CredentialUse is not null && CredentialSubscription == feed.Id)
        || Credentials.Any(access => access.SubscriptionId == feed.Id && access.Status != NewsCredentialStatus.Revoked);

    public Task RefreshAsync() => RunAsync(async (_, ct) =>
    {
        var job = await orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"),
            NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews), ct);
        Status = job.IsTerminal ? job.Message : "Feed refresh requested. See Queue for details.";
    });

    public Task RefreshDigestAsync() => RunAsync(async (_, ct) =>
    {
        var start = await digestRuns.StartAsync(ct);
        if (start.Job is { } job)
        {
            Status = job.IsTerminal ? job.Message : "Digest requested. See Agent runs for details.";
        }
        else
        {
            Error = start.Error;
        }
    }, savedDataError: "Unable to queue the News digest. Try again.");

    public Task AddAsync(string url) => RunAsync(async (owner, ct) =>
    {
        var added = await subscriptions.AddAsync(url, ct);
        if (added && !ct.IsCancellationRequested)
            SetupResult = $"Feed saved from {SourceName(url)}. Stories are added when feeds refresh.";
        Status = added ? "Feed added." : "You already follow this feed.";
        AddFormKey++;
        await ReloadAsync(owner, ct);
    });

    public Task FollowOpmlAsync(string url) => RunAsync(async (owner, ct) =>
    {
        var followed = await subscriptions.FollowOpmlAsync(url, ct);
        OpmlFormKey++;
        if (followed)
        {
            if (!ct.IsCancellationRequested)
                SetupResult = $"List followed from {SourceName(url)}.";
            var job = await orchestrator.QueueAsync(new TabWorkRequest(Guid.NewGuid().ToString("N"),
                NewsRefreshRequest.Source, NewsRefreshRequest.Title, Kind: NewsJobKinds.RefreshNews), ct);
            Status = job.IsTerminal
                ? "Following the list. Its feeds will be added on the next refresh."
                : "Following the list. Its feeds will be added when news refreshes; see Queue for details.";
            if (!ct.IsCancellationRequested && SetupResult is { } result)
                SetupResult = $"{result} Its feeds are added by refresh.";
        }
        else
        {
            Status = "You already follow this list.";
        }
        await ReloadAsync(owner, ct);
    });

    public void StartUnfollow(NewsOpmlListView list) => Unfollowing = list.Id;

    public void CancelUnfollow() => Unfollowing = null;

    public Task UnfollowOpmlAsync(NewsOpmlListView list) => RunAsync(async (owner, ct) =>
    {
        var removed = await subscriptions.UnfollowOpmlAsync(list.Id, ct);
        Unfollowing = null;
        Status = removed ? "List unfollowed, with the feeds it added. Saved stories are kept." : "You no longer follow this list.";
        await ReloadAsync(owner, ct);
    });

    public Task PreviewAsync(InputFileChangeEventArgs args) => RunAsync(async (owner, ct) =>
    {
        Status = "Checking feeds for the preview…";
        try
        {
            if (args.File.Size > INewsSubscriptionStore.MaxOpmlBytes)
            {
                throw new FeedInputException("The OPML file exceeds 1 MiB.");
            }
            await using var stream = args.File.OpenReadStream(INewsSubscriptionStore.MaxOpmlBytes, ct);
            Preview = await subscriptions.PreviewAsync(stream, ct);
        }
        finally
        {
            FileInputKey++;
            Status = null;
        }
    });

    public Task ConfirmImportAsync() => Preview is { } preview ? RunAsync(async (owner, ct) =>
    {
        var saved = await subscriptions.ConfirmAsync(preview, ct);
        Preview = null;
        var skipped = preview.Rows.Count(row => row.Disposition == ImportDisposition.New) - saved;
        Status = skipped == 0 ? $"Imported {saved} feeds." : $"Imported {saved} feeds; skipped {skipped} already followed.";
        if (saved > 0 && !ct.IsCancellationRequested)
            SetupResult = $"{Status} Stories are added when feeds refresh.";
        await ReloadAsync(owner, ct);
    }) : Task.CompletedTask;

    internal void ClearSetupResult() => SetupResult = null;

    // Don't echo credentials, query strings, or fragments in an outcome.
    private static string SourceName(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? $"{uri.Authority}{uri.AbsolutePath}"
            : "the submitted address";

    public void CancelImport()
    {
        Preview = null;
        Error = null;
        Status = "Import canceled. No feeds were saved.";
    }

    public void StartEdit(Guid feed)
    {
        Removing = null;
        Editing = feed;
    }

    public void CancelEdit() => Editing = null;

    public Task SaveEditAsync(Guid id, FeedEdit edit) => RunAsync(async (owner, ct) =>
    {
        var result = await subscriptions.EditAsync(id, edit.Version, edit.Title, edit.Group, edit.Paused, ct);
        Editing = null;
        Status = result switch
        {
            NewsEditResult.Updated => "Subscription updated.",
            NewsEditResult.Conflict => "This feed changed in another tab, so your edit wasn't saved. The latest version is shown; edit it again.",
            _ => "This feed is no longer in your subscriptions."
        };
        await ReloadAsync(owner, ct);
    });

    public void StartRemoval(Guid feed)
    {
        Editing = null;
        Removing = feed;
    }

    public void CancelRemoval() => Removing = null;

    public Task RemoveAsync(Guid id) => RunAsync(async (owner, ct) =>
    {
        var removed = await subscriptions.RemoveAsync(id, ct);
        Removing = null;
        Status = removed ? "Feed removed." : "This feed is no longer in your subscriptions.";
        await ReloadAsync(owner, ct);
    });

    public void StartCredential(NewsSubscriptionView? feed, NewsCredentialUse use)
    {
        CloseCredential();
        CredentialSubscription = feed?.Id;
        CredentialUse = use;
        CredentialScheme = NewsCredentialScheme.Basic;
        var saved = feed is null ? null : FindCredential(feed.Id, use);
        CredentialTarget = use == NewsCredentialUse.Feed ? feed?.FeedUrl ?? "" : saved?.Origin ?? "";
        CredentialTargetLocked = saved is not null || (feed is not null && use == NewsCredentialUse.Feed);
    }

    public void CloseCredential()
    {
        CredentialUse = null;
        CredentialFormKey++;
    }

    public Task SaveCredentialAsync(CredentialSubmission submission) => CredentialUse is { } use ? RunAsync(async (owner, ct) =>
    {
        var addingFeed = CredentialSubscription is null && use == NewsCredentialUse.Feed;
        // Re-keying the form drops the typed secret; the target and scheme stay so a failed save can be retried.
        CredentialTarget = submission.Target;
        CredentialScheme = submission.Input.Scheme;
        CredentialFormKey++;
        if (!await credentials.SaveAsync(CredentialSubscription, use, submission.Target, submission.Input, ct))
        {
            throw new FeedInputException("Credentials were not saved. For an existing feed, use its reconnect action.");
        }
        CloseCredential();
        Status = "Credentials saved. Refresh feeds to check access.";
        if (addingFeed && !ct.IsCancellationRequested)
            SetupResult = $"Private feed saved from {SourceName(submission.Target)}. Refresh feeds to check access.";
        Digest = null;
        await ReloadAsync(owner, ct);
    }) : Task.CompletedTask;

    public Task RevokeAsync(NewsCredentialView access) => RunAsync(async (owner, ct) =>
    {
        var revoked = await credentials.RevokeAsync(access.SubscriptionId, access.Use, ct);
        Status = revoked ? "Access revoked and the saved credentials deleted." : "This access has already changed.";
        Digest = null;
        await ReloadAsync(owner, ct);
    });

    public Task SetConsentAsync(NewsCredentialView access) => RunAsync(async (owner, ct) =>
    {
        var allow = !access.AllowRemoteArticleText;
        var saved = await credentials.SetConsentAsync(access.SubscriptionId, access.Origin, allow, ct);
        Status = !saved ? "This access has already changed." : allow
            ? "Full article text is allowed for AI summaries." : "AI summaries will use excerpts only.";
        await ReloadAsync(owner, ct);
    });

    public Task AddPublisherAsync(NewsPublisherInput input) => RunAsync(async (owner, ct) =>
    {
        await publishers.AddAsync(input, ct);
        PublisherFormKey++;
        Status = $"Added {input.Name.Trim()} to your supported publishers.";
        Publishers = await publishers.ListAsync(ct);
    });

    public void StartPublisherEdit(NewsPublisherView publisher)
    {
        RemovingPublisher = null;
        EditingPublisher = publisher.Id;
    }

    public void CancelPublisherEdit() => EditingPublisher = null;

    public Task UpdatePublisherAsync((NewsPublisherView Publisher, NewsPublisherInput Input) edit) => RunAsync(async (owner, ct) =>
    {
        try
        {
            await publishers.UpdateAsync(edit.Publisher.Id, edit.Input, ct);
            EditingPublisher = null;
            Status = $"Saved {edit.Input.Name.Trim()}.";
        }
        finally
        {
            Publishers = await publishers.ListAsync(ct);
        }
    });

    public void StartPublisherRemoval(NewsPublisherView publisher)
    {
        EditingPublisher = null;
        RemovingPublisher = publisher.Id;
    }

    public void CancelPublisherRemoval() => RemovingPublisher = null;

    public Task RemovePublisherAsync(NewsPublisherView publisher) => RunAsync(async (owner, ct) =>
    {
        var removed = await publishers.RemoveAsync(publisher.Id, ct);
        RemovingPublisher = null;
        Status = removed
            ? $"Removed {publisher.Name}."
            : "This publisher was already removed.";
        Publishers = await publishers.ListAsync(ct);
    });

    private string RefreshFingerprint() =>
        string.Join("|", RefreshJobs.Select(job => $"{job.Id}:{job.UpdatedAt.UtcTicks}"));

    private async Task ReloadAsync(Guid owner, CancellationToken ct)
    {
        var fingerprint = RefreshFingerprint();
        var feeds = await subscriptions.ListAsync(ct);
        Credentials = await credentials.ListAsync(ct);
        Publishers = await publishers.ListAsync(ct);
        OpmlLists = await subscriptions.ListOpmlAsync(ct);
        if (Digest is null || ActiveRefresh is null)
        {
            Digest = await subscriptions.ReadDigestAsync(ct);
        }
        Feeds = feeds;
        _refreshFingerprint = fingerprint;
    }

    private async Task RunAsync(Func<Guid, CancellationToken, Task> action, bool preserveNotice = false,
        string? savedDataError = null)
    {
        if (Busy || Owner is not Guid owner)
        {
            return;
        }

        Busy = true;
        Error = null;
        if (!preserveNotice)
        {
            Status = null;
            ClearSetupResult();
        }
        var ct = _lifetime.Token;
        try
        {
            await action(owner, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Switching panes discards an unfinished preview.
        }
        catch (FeedInputException ex)
        {
            Error = ex.Message;
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Unable to read an OPML upload");
            Error = "Unable to read the OPML file. Choose it again to retry.";
        }
        catch (Exception ex) when (failures.IsSavedDataUnavailable(ex))
        {
            logger.LogWarning(ex, "Unable to access saved News data");
            Error = savedDataError ?? (Status is null && SetupResult is null
                ? "Unable to access subscriptions. Try again."
                : "Unable to reload subscriptions. Reopen News to see the latest list.");
        }
        finally
        {
            Busy = false;
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

/// <summary>A story's reconnect action, if any, and whether its full article text may reach AI summaries.</summary>
/// <param name="ReconnectFeed">Set when the feed's article credentials should be reconnected.</param>

/// <summary>Edited subscription fields and the version they were opened at, which detects edits from another tab.</summary>
public sealed record FeedEdit(uint Version, string Title, string? Group, bool Paused);

public sealed record CredentialSubmission(string Target, NewsCredentialInput Input)
{
    public override string ToString() => nameof(CredentialSubmission);
}
