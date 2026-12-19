using System.Collections;
// From the Microsoft.Extensions.Features package, not the ASP.NET Core framework.
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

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
/// One owner's connected account, bound for one job or request. <see cref="Features"/> holds what the account can do; a
/// feature is present only when the provider supports it, its scopes were granted and the owner's settings allow it.
/// Feature presence is a snapshot, not an authorization check: writes still check the grant when they commit.
/// </summary>
public interface IConnectedAccount
{
    /// <summary>The owner-scoped connection alias, never a provider account ID.</summary>
    string Alias { get; }

    AccountProviderKind Provider { get; }

    /// <summary>The provider's display name for the account. Untrusted provider text.</summary>
    string DisplayName { get; }

    /// <summary>The account's features. Read-only once the account is bound.</summary>
    IFeatureCollection Features { get; }

    /// <summary>
    /// A one-shot token that fires when the account is reconnected or disconnected or its settings change, such as cleanup
    /// being turned on. It can also fire on the owner change poll. Anything that keeps this bound account drops it when
    /// the token fires and resolves the account again.
    /// </summary>
    IChangeToken ChangeToken { get; }
}

/// <summary>Builds an owner's connected account from its stored grant. Each call binds a new account for that owner.</summary>
public interface IConnectedAccountResolver
{
    /// <summary>Returns the owner's account, or null when the owner has no readable connection with that alias.</summary>
    Task<IConnectedAccount?> GetAsync(Guid ownerId, string alias, CancellationToken ct);
}

/// <summary>
/// The features an account's provider can offer, whether or not this account has them. It lets
/// <see cref="ConnectedAccountExtensions.Require{T}"/> tell an unsupported feature from one the grant or settings don't allow.
/// </summary>
public sealed class AccountFeatureSupport(IEnumerable<Type> supported)
{
    private readonly HashSet<Type> _supported = [.. supported];

    public bool Supports(Type feature) => _supported.Contains(feature);
}

public enum AccountFeatureUnavailableReason
{
    /// <summary>The provider can't do this.</summary>
    NotSupported,

    /// <summary>The provider can, but the account's grant or settings don't allow it. The owner can reconnect to allow it.</summary>
    NotAllowed,
}

/// <summary>A required account feature is missing. Its message names only the feature and provider kind.</summary>
public sealed class AccountFeatureUnavailableException(Type feature, AccountProviderKind provider, AccountFeatureUnavailableReason reason)
    : InvalidOperationException(reason == AccountFeatureUnavailableReason.NotSupported
        ? $"{provider.Label} accounts don't support {feature.Name}."
        : $"This {provider.Label} account doesn't allow {feature.Name}.")
{
    public Type Feature { get; } = feature;
    public AccountProviderKind Provider { get; } = provider;
    public AccountFeatureUnavailableReason Reason { get; } = reason;
}

public static class ConnectedAccountExtensions
{
    /// <summary>The account's <typeparamref name="T"/> feature, or null when it doesn't have one.</summary>
    public static T? Get<T>(this IConnectedAccount account) where T : class => account.Features.Get<T>();

    public static bool Has<T>(this IConnectedAccount account) where T : class => account.Features.Get<T>() is not null;

    /// <summary>The account's <typeparamref name="T"/> feature.</summary>
    /// <exception cref="AccountFeatureUnavailableException">The account doesn't have the feature.</exception>
    public static T Require<T>(this IConnectedAccount account) where T : class =>
        account.Features.Get<T>() ?? throw new AccountFeatureUnavailableException(typeof(T), account.Provider,
            account.Features.Get<AccountFeatureSupport>()?.Supports(typeof(T)) == true
                ? AccountFeatureUnavailableReason.NotAllowed : AccountFeatureUnavailableReason.NotSupported);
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

    private static InvalidOperationException ReadOnly() => new("The account's features can't change after it is bound.");
}
