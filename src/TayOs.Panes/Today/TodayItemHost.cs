using Microsoft.AspNetCore.Components;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Cascaded by <see cref="TodayTab"/> to the items it renders so they share its loaded state, and so their callbacks
/// re-render the whole tab rather than only the item.
/// </summary>
public sealed class TodayItemHost(TodayPaneState state, IHandleEvent tab)
{
    public TodayPaneState State => state;

    public EventCallback<T> Callback<T>(Func<T, Task> callback) => EventCallback.Factory.Create(tab, callback);
}
