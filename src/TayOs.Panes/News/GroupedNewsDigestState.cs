using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services.News;

namespace TayOs.Components.Panes.News;

public sealed class GroupedNewsDigestState(
    INewsGroupedDigestReader reader,
    INewsPreferenceSettings preferenceSettings,
    IPaneFailures failures,
    ILogger logger) : IDisposable
{
    private CancellationTokenSource? _ownerLifetime;
    private readonly HashSet<Guid> _savingOwners = [];
    private Guid _owner;
    private string? _completion;
    private int _loadVersion;
    private int _preferenceVersion;
    private bool _disposed;

    public NewsGroupedDigest? Digest { get; private set; }
    public IReadOnlyList<NewsPreference>? Preferences { get; private set; }
    public NewsRanking? Ranking { get; private set; }
    public PreferenceFailure? PreferenceError { get; private set; }
    public bool Saving => _savingOwners.Contains(_owner);
    public bool Loading { get; private set; }
    public bool LoadFailed { get; private set; }

    public enum PreferenceFailure { InvalidTopic, InvalidSource, LimitReached, Unavailable }

    public Task UpdateAsync(Guid owner, WorkItemProgress? latestJob)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var completion = latestJob is { Status: WorkItemStatus.Completed } ? latestJob.Id : null;
        if (_ownerLifetime is null || _owner != owner)
        {
            var previous = _ownerLifetime;
            _ownerLifetime = new();
            _owner = owner;
            Digest = null;
            Preferences = null;
            Ranking = null;
            PreferenceError = null;
            CancelAndDispose(previous);
        }
        else if (completion is null || completion == _completion)
        {
            return Task.CompletedTask;
        }

        _completion = completion;
        return ReloadAsync();
    }

    public async Task ReloadAsync()
    {
        if (_ownerLifetime is null || _disposed)
        {
            return;
        }

        var owner = _owner;
        var ct = _ownerLifetime.Token;
        var load = ++_loadVersion;
        Loading = true;
        LoadFailed = false;
        try
        {
            var digest = await reader.ReadLatestAsync(ct);
            if (!IsCurrent())
            {
                return;
            }

            var version = _preferenceVersion;
            IReadOnlyList<NewsPreference> preferences;
            try
            {
                preferences = await preferenceSettings.ListAsync(ct);
            }
            catch (Exception ex) when (IsCurrent() && version != _preferenceVersion && Preferences is { } refreshed
                && failures.IsSavedDataUnavailable(ex))
            {
                logger.LogWarning(ex, "Unable to reload News preferences; using the list refreshed by a save.");
                preferences = refreshed;
            }
            if (IsCurrent())
            {
                Digest = digest;
                if (version == _preferenceVersion || Preferences is null)
                {
                    Preferences = preferences;
                }
                Rerank();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (failures.IsSavedDataUnavailable(ex))
        {
            logger.LogWarning(ex, "Unable to read the grouped News digest.");
            if (IsCurrent())
            {
                LoadFailed = true;
            }
        }
        finally
        {
            if (IsCurrent())
            {
                Loading = false;
            }
        }

        bool IsCurrent() => !ct.IsCancellationRequested && load == _loadVersion;
    }

    public Task ChangeAsync(NewsPreferenceChange change, Action onAdded)
    {
        if (!CanSave)
        {
            return Task.CompletedTask;
        }

        if (NewsPreferences.Normalize(change.Kind, change.Value) is null)
        {
            PreferenceError = change.Kind == NewsPreferenceKind.Topic
                ? PreferenceFailure.InvalidTopic
                : PreferenceFailure.InvalidSource;
            return Task.CompletedTask;
        }

        return SaveAsync(async (owner, ct) =>
        {
            var saved = await preferenceSettings.SetAsync(change.Kind, change.Value, change.Weight, ct);
            if (!ct.IsCancellationRequested)
            {
                if (!saved)
                {
                    PreferenceError = PreferenceFailure.LimitReached;
                }
                else if (change.Weight is not null)
                {
                    onAdded();
                }
            }
        });
    }

    public Task ResetAsync() => SaveAsync((_, ct) => preferenceSettings.ResetAsync(ct));

    private bool CanSave => !_disposed && _ownerLifetime is not null && !Saving;

    private async Task SaveAsync(Func<Guid, CancellationToken, Task> save)
    {
        if (!CanSave || _ownerLifetime is null)
        {
            return;
        }

        var owner = _owner;
        var ct = _ownerLifetime.Token;
        _savingOwners.Add(owner);
        PreferenceError = null;
        try
        {
            await save(owner, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var preferences = await preferenceSettings.ListAsync(ct);
            if (!ct.IsCancellationRequested)
            {
                // Also invalidate reads that started while this save was in flight.
                ++_preferenceVersion;
                Preferences = preferences;
                Rerank();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (failures.IsSavedDataUnavailable(ex))
        {
            logger.LogWarning(ex, "Unable to save News preferences.");
            if (!ct.IsCancellationRequested)
            {
                PreferenceError = PreferenceFailure.Unavailable;
            }
        }
        finally
        {
            _savingOwners.Remove(owner);
        }
    }

    private void Rerank() => Ranking = Digest is { } digest && Preferences is { } preferences
        ? NewsPreferences.Rank(digest, preferences.ToArray())
        : null;

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            CancelAndDispose(_ownerLifetime);
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? lifetime)
    {
        using (lifetime)
        {
            lifetime?.Cancel();
        }
    }
}
