using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using TayOs.Components.Panes.Layout;
using TayOs.Services;

namespace TayOs.Components.Panes.Appearance;

public sealed class AppearanceSection : SettingsSectionView<AppearanceSettingsTab>
{
    public override string Id => "appearance";
    public override string Title => "Appearance";
    public override string Icon => "◐";
    public override UserFeatureRequirement ConfiguredWhen => UserFeatureRequirement.Never;
}

public sealed class AppearanceSettingsTab : ControlPane
{
    [Inject] private IPaneFailures Failures { get; set; } = default!;
    [Inject] private ILogger<AppearanceSettingsTab> Logger { get; set; } = default!;

    private IReadOnlyList<DesignStyle> _styles = [];
    private string? _saved;
    private bool _saving;
    private string? _error;
    private int _loadVersion;

    protected override Task OnInitializedAsync()
    {
        if (User?.Features.Get<IUserDesign>() is null)
            return Task.CompletedTask;
        Watch(IUserDesign.Changed, LoadAsync);
        return LoadAsync();
    }

    protected override IEnumerable<PaneControl> DescribeControls()
    {
        if (_error is { } error)
            yield return new PaneStateControl("design-style-error", PaneRegion.Main, PaneStateKind.Notice, error,
                _saved is null ? new("Try again", Handle(LoadAsync)) : null);
        var design = _saved is { } saved ? new DesignPicker(_styles, saved, _saving, Handle<string>(SaveAsync)) : null;
        yield return PaneControl.For<AppearanceSettings, AppearanceModel>("appearance-settings", PaneRegion.Main, new(design));
    }

    private async Task LoadAsync()
    {
        var version = ++_loadVersion;
        try
        {
            if (User is not { } user)
                return;
            var design = user.Design;
            var style = await design.GetAsync(Lifetime);
            if (version == _loadVersion)
            {
                _styles = design.Styles;
                _saved = style.Id;
                if (!_saving)
                    _error = null;
            }
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not load the design style ({FailureType}).", ex.GetType().Name);
            if (version == _loadVersion && _saved is null)
                _error = "Design styles are temporarily unavailable.";
        }
    }

    private async Task SaveAsync(string styleId)
    {
        if (_saving || User is not { } user || styleId == _saved)
            return;
        _saving = true;
        _error = null;
        try
        {
            await user.Design.SetAsync(styleId, Lifetime);
            _saved = styleId;
        }
        catch (OperationCanceledException) when (Lifetime.IsCancellationRequested)
        {
        }
        catch (UnknownDesignStyleException ex)
        {
            _error = ex.Message;
        }
        catch (Exception ex) when (Failures.IsTransient(ex) || Failures.IsSavedDataUnavailable(ex))
        {
            Logger.LogWarning("Could not save the design style ({FailureType}).", ex.GetType().Name);
            _error = "Your design style could not be saved. The previous style is still selected.";
        }
        finally
        {
            _saving = false;
        }
    }
}

public sealed record AppearanceModel(DesignPicker? Design);

/// <summary>The owner's saved style and the catalog to choose from. A failed save keeps <paramref name="Selected"/>.</summary>
public sealed record DesignPicker(IReadOnlyList<DesignStyle> Styles, string Selected, bool Saving, EventCallback<string> Change);
