using Microsoft.Extensions.Logging;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>Whether the owner has each kind of source its panes contribute, and how to add more.</summary>
internal sealed class TodaySetupState(IReadOnlyList<ISettingsSection> sections, IPaneFailures failures, ILogger logger)
{
    private Guid? _owner;
    private bool?[]? _configured;
    private int _version;

    public bool HasSections => sections.Count > 0;
    public bool IsOwner(Guid owner) => _owner == owner;
    public bool Loaded => _configured is not null;
    public bool Welcome => HasSections && _configured?.All(has => has == false) == true;
    public bool Confirmed => _configured?.Contains(true) == true;

    /// <summary>The choices this server supports, primary first and otherwise in registration order.</summary>
    public IReadOnlyList<PaneControl> Choices() =>
        sections.SelectMany(section => section.SetupActions).Where(action => action.Visible)
            .OrderByDescending(action => action is PaneButtonControl { Button.Kind: PaneActionKind.Primary }).ToArray();

    public async Task LoadAsync(ITayOsUser user, CancellationToken ct)
    {
        if (_owner != user.Id)
        {
            _owner = user.Id;
            _configured = null;
        }
        var version = ++_version;
        var configured = new bool?[sections.Count];
        for (var index = 0; index < sections.Count; index++)
        {
            configured[index] = await sections[index].ConfiguredWhen.ReadAsync(user, failures, logger, ct);
        }
        if (_version == version && !ct.IsCancellationRequested)
            _configured = configured;
    }

    public void Reset()
    {
        _owner = null;
        _configured = null;
        _version++;
    }
}
