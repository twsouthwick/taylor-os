using System.Collections.Immutable;
using TayOs.Services;

namespace TayOs.Cards;

/// <summary>
/// Runs a card action verb for the user handed to the pane. Register one handler per verb; verbs without a handler render disabled.
/// A handler treats the request as untrusted input: validate the data, use the supplied user (never an owner from the card), and keep every
/// server-side capability, grant and explicit-approval check. A card can request an action but never approve one.
/// </summary>
public interface ICardActionHandler
{
    /// <summary>The verb this handler runs; it must satisfy <see cref="CardActionRules.IsValidVerb"/>.</summary>
    string Verb { get; }

    Task<CardActionResult> RunAsync(ITayOsUser user, CardActionRequest request, CancellationToken cancellationToken);
}

public sealed record CardActionRequest(string Verb, ImmutableDictionary<string, string> Data);

/// <summary>The plain-text outcome shown below the card's actions.</summary>
public sealed record CardActionResult(bool Succeeded, string Message)
{
    public static CardActionResult Done(string message) => new(true, message);
    public static CardActionResult Failed(string message) => new(false, message);
}
