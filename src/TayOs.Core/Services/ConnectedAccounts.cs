using System.Collections;
// From the Microsoft.Extensions.Features package, not the ASP.NET Core framework.
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using TayOs.Calendar;
using TayOs.Mail;

namespace TayOs.Services;

/// <summary>
/// The provider behind a connected account. <see cref="Id"/> is the stored provider key and <see cref="Label"/> its display
/// name. Each account provider supplies its own kind, so consumers don't need to change when a provider is added.
/// </summary>
public sealed record AccountProviderKind(string Id, string Label)
{
    /// <summary>The company that runs the provider's services, such as "Microsoft", for messages about its APIs.</summary>
    public string Service { get; init; } = Label;

    /// <summary>The name of the provider's calendar, such as "Outlook" or "Google", for calendar messages.</summary>
    public string CalendarLabel { get; init; } = Label;

    public override string ToString() => Label;
}

/// <summary>
/// Something whose capabilities are exposed as features, such as a connected account or a followed feed. A feature is
/// present only when the source supports it and is allowed it. Feature presence is a snapshot, not an authorization check.
/// </summary>
public interface IFeatureHost
{
    /// <summary>The source's features. Read-only once the source is bound.</summary>
    IFeatureCollection Features { get; }

    /// <summary>
    /// A one-shot token that fires when the source changes, such as a reconnect or a settings change. Anything that keeps
    /// this bound source drops it when the token fires and resolves the source again.
    /// </summary>
    IChangeToken ChangeToken { get; }
}

/// <summary>
/// One owner's connected account, bound for one job or request. <see cref="IFeatureHost.Features"/> holds what the account
/// can do; a feature is present only when the provider supports it, its scopes were granted and the owner's settings allow
/// it. Feature presence is a snapshot, not an authorization check: writes still check the grant when they commit. The
/// <see cref="IFeatureHost.ChangeToken"/> fires when the account is reconnected or disconnected or its settings change, such
/// as cleanup being turned on, and can also fire on the owner change poll.
/// </summary>
public interface IConnectedAccount : IFeatureHost
{
    /// <summary>The owner-scoped connection alias, never a provider account ID.</summary>
    string Alias { get; }

    AccountProviderKind Provider { get; }

    /// <summary>The provider's display name for the account. Untrusted provider text.</summary>
    string DisplayName { get; }
}

public static class ConnectedAccountExtensions
{
    extension(IConnectedAccount account)
    {
        public IInboxChangesFeature? Inbox => account.Get<IInboxChangesFeature>();
        public IConversationFeature? Conversations => account.Get<IConversationFeature>();
        public IMessageLinkFeature? MessageLink => account.Get<IMessageLinkFeature>();
        public ICalendarReadFeature? Calendar => account.Get<ICalendarReadFeature>();
        public ICalendarWriteFeature? CalendarWrites => account.Get<ICalendarWriteFeature>();
        public bool CanCleanUp => account.Has<IMailMoveFeature>();
    }
}

/// <summary>
/// The features a source's kind can offer, whether or not this source has them. It lets
/// <see cref="FeatureHostExtensions.Require{T}"/> tell an unsupported feature from one the source isn't allowed.
/// </summary>
/// <param name="sourceKind">The kind of source, such as "Outlook", for messages. Never names a specific source.</param>
public sealed class FeatureSupport(string sourceKind, IEnumerable<Type> supported)
{
    private readonly HashSet<Type> _supported = [.. supported];

    public string SourceKind { get; } = sourceKind;

    public bool Supports(Type feature) => _supported.Contains(feature);
}

public enum FeatureUnavailableReason
{
    /// <summary>The source's kind can't do this.</summary>
    NotSupported,

    /// <summary>The kind can, but this source's grant or settings don't allow it. For an account, the owner can reconnect.</summary>
    NotAllowed,
}

/// <summary>A required feature is missing. Its message names only the feature and the source kind.</summary>
public sealed class FeatureUnavailableException(Type feature, string sourceKind, FeatureUnavailableReason reason)
    : InvalidOperationException(reason == FeatureUnavailableReason.NotSupported
        ? $"{sourceKind} sources don't support {feature.Name}."
        : $"This {sourceKind} source doesn't allow {feature.Name}.")
{
    public Type Feature { get; } = feature;
    public string SourceKind { get; } = sourceKind;
    public FeatureUnavailableReason Reason { get; } = reason;
}

public static class FeatureHostExtensions
{
    /// <summary>The source's <typeparamref name="T"/> feature, or null when it doesn't have one.</summary>
    public static T? Get<T>(this IFeatureHost host) where T : class => host.Features.Get<T>();

    public static bool Has<T>(this IFeatureHost host) where T : class => host.Features.Get<T>() is not null;

    /// <summary>The source's <typeparamref name="T"/> feature.</summary>
    /// <exception cref="FeatureUnavailableException">The source doesn't have the feature.</exception>
    public static T Require<T>(this IFeatureHost host) where T : class
    {
        if (host.Features.Get<T>() is { } feature)
        {
            return feature;
        }

        var support = host.Features.Get<FeatureSupport>();
        throw new FeatureUnavailableException(typeof(T), support?.SourceKind ?? "Unknown",
            support?.Supports(typeof(T)) == true ? FeatureUnavailableReason.NotAllowed : FeatureUnavailableReason.NotSupported);
    }
}

/// <summary>A copy of a feature collection that rejects changes.</summary>
public sealed class ReadOnlyFeatureCollection : IFeatureCollection
{
    private readonly Dictionary<Type, object> _features;

    public ReadOnlyFeatureCollection(IFeatureCollection features)
    {
        _features = features.ToDictionary(pair => pair.Key, pair => pair.Value);
    }

    public bool IsReadOnly => true;
    public int Revision => 0;

    public object? this[Type key]
    {
        get => _features.GetValueOrDefault(key);
        set => throw ReadOnly();
    }

    public TFeature? Get<TFeature>() => (TFeature?)this[typeof(TFeature)];

    public void Set<TFeature>(TFeature? instance) => throw ReadOnly();

    public IEnumerator<KeyValuePair<Type, object>> GetEnumerator() => _features.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static InvalidOperationException ReadOnly() => new("A source's features can't change after it is bound.");
}
