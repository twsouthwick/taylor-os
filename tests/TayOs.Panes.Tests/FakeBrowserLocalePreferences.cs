using TayOs.Components.Panes;

namespace TayOs.Panes.Tests;

internal sealed class FakeBrowserLocalePreferences(bool? customaryUnits = null) : IBrowserLocalePreferences
{
    public Task<bool?> UsesUsCustomaryUnitsAsync(CancellationToken ct) => Task.FromResult(customaryUnits);
}
