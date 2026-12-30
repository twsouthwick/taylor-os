using System.Collections;
// From the Microsoft.Extensions.Features package, not the ASP.NET Core framework.
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using TayOs.Accounts;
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

    public string? AccountTypeHint { get; init; }

    /// <summary>The name of the provider's calendar, such as "Outlook" or "Google", for calendar messages.</summary>
    public string CalendarLabel { get; init; } = Label;

    public override string ToString() => Label;
}

/// <summary>
/// Something whose capabilities are exposed as features, such as a connected account or a followed feed. A feature is
/// present only when the source supports it and is allowed it. Use <c>Features.Get&lt;T&gt;()</c>, which returns null when
/// the feature is missing, or <c>Features.GetRequiredFeature&lt;T&gt;()</c> where it must be present. Feature presence is
/// a snapshot, not an authorization check.
/// </summary>
public interface IFeatureHost
{
    /// <summary>The source's features, as the links of its feature chain set them.</summary>
    IFeatureCollection Features { get; }

    /// <summary>
    /// A one-shot token that fires when the source changes, such as a reconnect or a settings change. Anything that keeps
    /// this bound source drops it when the token fires and resolves the source again.
    /// </summary>
    IChangeToken ChangeToken { get; }
}

/// <summary>
/// One owner's connected account, bound in the owner's scope. <see cref="IFeatureHost.Features"/> holds what the account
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
        public ConnectedAccountAccess Access => account.Features.Get<AccountAccess>()?.Granted ?? ConnectedAccountAccess.None;
        public IInboxChangesFeature? Inbox => account.Features.Get<IInboxChangesFeature>();
        public IMailFoldersFeature? Folders => account.Features.Get<IMailFoldersFeature>();
        public IConversationFeature? Conversations => account.Features.Get<IConversationFeature>();
        public IMessageBodyFeature? MessageBodies => account.Features.Get<IMessageBodyFeature>();
        public IRawMessageFeature? RawMessages => account.Features.Get<IRawMessageFeature>();
        public IMessageLinkFeature? MessageLink => account.Features.Get<IMessageLinkFeature>();
        public ICalendarReadFeature? Calendar => account.Features.Get<ICalendarReadFeature>();
        public ICalendarWriteFeature? CalendarWrites => account.Features.Get<ICalendarWriteFeature>();
        public IMailMoveFeature? Cleanup => account.Features.Get<IMailMoveFeature>();
    }

    extension(IFeatureHost source)
    {
        /// <summary>
        /// Whether a module's link denied <typeparamref name="TFeature"/> for this source, rather than the provider or
        /// grant not offering it. Either way the feature isn't bound.
        /// </summary>
        public bool IsNotAllowed<TFeature>() where TFeature : class =>
            source.Features.Get<AccountFeatureDenials>()?.Features.Contains(typeof(TFeature)) == true;
    }
}

/// <summary>The access granted when an account was bound, for display rather than authorization.</summary>
public sealed record AccountAccess(ConnectedAccountAccess Granted);

/// <summary>The saved sign-in is unreadable. Its previous access is shown only for reconnect, not granted.</summary>
public sealed record AccountGrantUnreadable(ConnectedAccountAccess PreviousAccess);

/// <summary>A provider-managed account with no connect, reconnect or removal flow in Accounts settings.</summary>
public sealed record LocalAccount;

/// <summary>The features a link denied for an account with <c>Deny&lt;TFeature&gt;()</c>. It is set only when a link denied one.</summary>
public sealed class AccountFeatureDenials(IReadOnlySet<Type> features)
{
    public IReadOnlySet<Type> Features { get; } = features;
}

/// <summary>Features with requested scopes that the stored grant does not allow.</summary>
public sealed class AccountFeatureGrantRequirements(IReadOnlySet<Type> features)
{
    public IReadOnlySet<Type> Features { get; } = features;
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
