using Microsoft.AspNetCore.Components;
using TayOs.Services;

namespace TayOs.Components.Panes.Today;

/// <summary>
/// Cascaded by <see cref="TodayTab"/> to the items it renders so they share its loaded state, and so their callbacks
/// re-render the whole tab rather than only the item.
/// </summary>
public sealed class TodayItemHost(TodayPaneState state, IHandleEvent tab)
{
    public TodayPaneState State => state;
    public DateTimeOffset Now { get; } = state.Now;
    public CalendarAgenda? Agenda => _agenda ??= State.CreateAgenda(Now);
    internal TodayJobSummary Jobs { get; init; } = TodayJobSummary.Empty;
    private CalendarAgenda? _agenda;

    public EventCallback<T> Callback<T>(Func<T, Task> callback) => EventCallback.Factory.Create(tab, callback);
    public EventCallback Callback(Func<Task> callback) => EventCallback.Factory.Create(tab, callback);
}
