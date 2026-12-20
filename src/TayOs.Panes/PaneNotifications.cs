using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TayOs.Components.Panes;

public enum NotificationSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record NotificationAction(string Label, PaneDestination Destination);

public sealed record PaneNotification(string Message, NotificationSeverity Severity = NotificationSeverity.Info,
    NotificationAction? Action = null);

/// <summary>Publishes transient action feedback to the current dashboard, not to other circuits.</summary>
public sealed class PaneNotifications
{
    public event Func<PaneNotification, Task>? Published;

    public Task ShowAsync(PaneNotification notification) => Published is { } listeners
        ? Task.WhenAll(listeners.GetInvocationList().Cast<Func<PaneNotification, Task>>().Select(listener => listener(notification)))
        : Task.CompletedTask;
}

public static class PaneNotificationRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddPaneNotifications()
        {
            services.TryAddScoped<PaneNotifications>();
            return services;
        }
    }
}
