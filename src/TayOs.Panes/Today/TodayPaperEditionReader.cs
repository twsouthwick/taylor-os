using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;
using TayOs.Today;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Reads the owner's current Today Paper edition for the read-only edition block, as /today/paper shows it: the curated
/// edition for the same day, or else the edition built from saved sources. Curation and scheduling stay on /today/paper.
/// </summary>
internal sealed class TodayPaperEditionReader(ITodayPaperSource source, ITodayPaperCurations curations, IPaneFailures failures,
    TimeProvider clock, ILogger logger)
{
    private ITayOsUser? _user;
    private TodayPaperEdition? _baseline;
    private TodayPaperCurationState? _curation;
    private string? _error;
    private bool _watched;
    private int _read;

    /// <summary>The edition shown for <paramref name="user"/>, or null until it's read.</summary>
    public TodayPaperEdition? Shown(ITayOsUser user) =>
        !ReferenceEquals(user, _user) || _baseline is not { } baseline ? null
            : _curation?.Completed is { } curated && curated.Date == baseline.Date ? curated : baseline;

    public string? Error(ITayOsUser user) => ReferenceEquals(user, _user) ? _error : null;

    /// <summary>Whether <paramref name="user"/>'s edition is already read for the current local day.</summary>
    public bool IsCurrent(ITayOsUser user, DateTimeOffset now) => ReferenceEquals(user, _user) && _baseline is { } baseline
        && TodayPaperDailySchedule.LocalDate(now, baseline.Zone) == baseline.Date;

    /// <summary>Returns true the first time it's called for a user, so the page watches their curation once.</summary>
    public bool Watch(ITayOsUser user)
    {
        Bind(user);
        if (_watched)
            return false;
        _watched = true;
        return true;
    }

    /// <summary>
    /// Rereads the curation and, when <paramref name="rebuild"/> is set, on a new local day or after a failure, the edition
    /// from saved sources.
    /// </summary>
    public async Task RefreshAsync(ITayOsUser user, TimeZoneInfo zone, string? zoneNotice, bool rebuild, CancellationToken ct)
    {
        Bind(user);
        var version = ++_read;
        var baseline = _baseline;
        var curation = _curation;
        string? error = null;
        try
        {
            if (rebuild || !IsCurrent(user, clock.GetUtcNow()))
                baseline = await source.ReadAsync(user, zone, zoneNotice, ct);
            try
            {
                curation = await curations.ReadAsync(user, ct);
            }
            catch (Exception ex) when (IsUnavailable(ex, ct))
            {
                // The edition from saved sources still shows; /today/paper reports the curation status.
                logger.LogWarning("The Today Paper curation status could not be read for the edition block ({FailureType}).", ex.GetType().Name);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            logger.LogWarning("The Today Paper could not be read for the edition block ({FailureType}).", ex.GetType().Name);
            error = "Today's edition couldn't be loaded. Open The Today Paper to try again.";
        }

        if (version != _read || !ReferenceEquals(user, _user))
            return;
        _baseline = error is null ? baseline : _baseline;
        _curation = curation;
        _error = _baseline is null ? error : null;
    }

    private void Bind(ITayOsUser user)
    {
        if (ReferenceEquals(user, _user))
            return;
        _user = user;
        _baseline = null;
        _curation = null;
        _error = null;
        _watched = false;
        _read++;
    }

    private bool IsUnavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && (ex is InvalidOperationException || failures.IsTransient(ex) || failures.IsSavedDataUnavailable(ex));
}
