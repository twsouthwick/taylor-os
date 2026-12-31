using Microsoft.Extensions.Logging;
using TayOs.Models;
using TayOs.Services;
using TayOs.Today;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Reads the owner's current Today Paper edition for the read-only edition block, as /today/paper shows it: the curated
/// edition for the same day, or else the edition built from saved sources. Curation and scheduling stay on /today/paper.
/// While a curated edition has stories that expire, one timer calls <see cref="Expired"/> at the next expiry.
/// </summary>
internal sealed class TodayPaperEditionReader(ITodayPaperSource source, ITodayPaperCurations curations, IPaneFailures failures,
    TimeProvider clock, ILogger logger) : IDisposable
{
    private ITimer? _expiry;
    private bool _disposed;
    private ITayOsUser? _user;
    private TodayPaperEdition? _baseline;
    private TodayPaperCurationState? _curation;
    private string? _error;
    private bool _watched;
    private bool _stale;
    private int _baselineRead;
    private int _curationRead;

    /// <summary>The edition shown for <paramref name="user"/>, or null until it's read.</summary>
    public TodayPaperEdition? Shown(ITayOsUser user) =>
        !ReferenceEquals(user, _user) || _baseline is not { } baseline ? null
            : _curation?.Completed is { } curated && curated.Date == baseline.Date ? curated : baseline;

    public string? Error(ITayOsUser user) => ReferenceEquals(user, _user) ? _error : null;

    /// <summary>Called from a timer thread when a story in the curated edition expires; the owner rereads with <see cref="RefreshAsync"/>.</summary>
    public Action? Expired { get; set; }

    public void Dispose()
    {
        _disposed = true;
        _expiry?.Dispose();
        _expiry = null;
    }

    /// <summary>Whether <paramref name="user"/>'s edition is read for the current local day and nothing has changed since.</summary>
    public bool IsCurrent(ITayOsUser user, DateTimeOffset now) => ReferenceEquals(user, _user) && !_stale && _baseline is { } baseline
        && TodayPaperDailySchedule.LocalDate(now, baseline.Zone) == baseline.Date;

    /// <summary>Records a change, such as a finished job, so the next refresh rebuilds the edition and rereads its curation.</summary>
    public void MarkStale() => _stale = true;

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
    /// Rereads the curation and, after <see cref="MarkStale"/>, on a new local day or after a failure, rebuilds the edition from
    /// saved sources. The two reads are versioned separately, so a curation reread never discards a rebuild in flight.
    /// </summary>
    public async Task RefreshAsync(ITayOsUser user, TimeZoneInfo zone, string? zoneNotice, CancellationToken ct)
    {
        Bind(user);
        var rebuild = !IsCurrent(user, clock.GetUtcNow());
        _stale = false;
        try
        {
            await Task.WhenAll(rebuild ? ReadBaselineAsync(user, zone, zoneNotice, ct) : Task.CompletedTask, ReadCurationAsync(user, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ReadBaselineAsync(ITayOsUser user, TimeZoneInfo zone, string? zoneNotice, CancellationToken ct)
    {
        var version = ++_baselineRead;
        TodayPaperEdition? baseline = null;
        string? error = null;
        try
        {
            baseline = await source.ReadAsync(user, zone, zoneNotice, ct);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            logger.LogWarning("The Today Paper could not be read for the edition block ({FailureType}).", ex.GetType().Name);
            error = "Today's edition couldn't be loaded. Open The Today Paper to try again.";
        }

        if (version != _baselineRead || !ReferenceEquals(user, _user))
            return;
        if (baseline is null)
        {
            // Keep any edition already shown, and retry on the next refresh.
            _stale = true;
            _error = _baseline is null ? error : null;
            return;
        }
        _baseline = baseline;
        _error = null;
    }

    private async Task ReadCurationAsync(ITayOsUser user, CancellationToken ct)
    {
        var version = ++_curationRead;
        TodayPaperCurationState curation;
        try
        {
            curation = await curations.ReadAsync(user, ct);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            // The edition from saved sources still shows; /today/paper reports the curation status.
            logger.LogWarning("The Today Paper curation status could not be read for the edition block ({FailureType}).", ex.GetType().Name);
            return;
        }

        if (version == _curationRead && ReferenceEquals(user, _user))
        {
            _curation = curation;
            ScheduleExpiry(curation.Completed?.NextExpiresAt);
        }
    }

    // One timer per reader, replaced after every curation read.
    private void ScheduleExpiry(DateTimeOffset? at)
    {
        _expiry?.Dispose();
        _expiry = null;
        if (_disposed || at is not { } expires)
            return;
        var due = expires - clock.GetUtcNow();
        _expiry = clock.CreateTimer(static state => ((TodayPaperEditionReader)state!).Expired?.Invoke(), this,
            due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void Bind(ITayOsUser user)
    {
        if (ReferenceEquals(user, _user))
            return;
        _user = user;
        _baseline = null;
        _curation = null;
        ScheduleExpiry(null);
        _error = null;
        _watched = false;
        _stale = false;
        _baselineRead++;
        _curationRead++;
    }

    private bool IsUnavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && (ex is InvalidOperationException || failures.IsTransient(ex) || failures.IsSavedDataUnavailable(ex));
}
