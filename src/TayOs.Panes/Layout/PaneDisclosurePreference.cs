using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace TayOs.Components.Panes.Layout;

internal sealed class PaneDisclosurePreference(bool initiallyExpanded)
{
    public bool Expanded { get; private set; } = initiallyExpanded;
    public bool Ready { get; private set; }

    public async Task RestoreAsync(IJSRuntime js, ILogger logger, string id)
    {
        try
        {
            var saved = await js.InvokeAsync<string?>("localStorage.getItem", Key(id));
            if (bool.TryParse(saved, out var expanded))
                Expanded = expanded;
        }
        catch (JSDisconnectedException)
        {
            return;
        }
        catch (JSException ex)
        {
            logger.LogWarning(ex, "Could not restore dashboard disclosure {DisclosureId}.", id);
        }
        Ready = true;
    }

    /// <summary>Expands without saving, for content that needs attention. The saved preference still applies next time.</summary>
    public void Open() => Expanded = true;

    public async Task ToggleAsync(IJSRuntime js, ILogger logger, string id)
    {
        if (!Ready)
            return;

        Expanded = !Expanded;
        try
        {
            await js.InvokeVoidAsync("localStorage.setItem", Key(id), Expanded ? "true" : "false");
        }
        catch (JSDisconnectedException)
        {
        }
        catch (JSException ex)
        {
            logger.LogWarning(ex, "Could not save dashboard disclosure {DisclosureId}.", id);
        }
    }

    private static string Key(string id) => $"tayos.dashboard.disclosure.{id}";
}
