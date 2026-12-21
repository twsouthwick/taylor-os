using System.Collections.Immutable;

namespace TayOs.Cards;

public sealed record Card
{
    internal Card(ImmutableArray<CardElement> body, string? fallbackText, bool usesFallback = false)
        => (Body, FallbackText, UsesFallback) = (body, fallbackText, usesFallback);

    public ImmutableArray<CardElement> Body { get; }
    public string? FallbackText { get; }
    public bool UsesFallback { get; }

    public static CardBuilder Create() => new();
}

public abstract record CardElement;

public sealed record TextBlock(string Text, bool Heading = false, bool Subtle = false) : CardElement;
public sealed record Fact(string Title, string Value);
public sealed record FactSet(ImmutableArray<Fact> Facts) : CardElement;
public sealed record Container(ImmutableArray<CardElement> Items, ContainerStyle Style = ContainerStyle.Default) : CardElement;

public sealed record ActionSet(ImmutableArray<CardAction> Actions) : CardElement;

/// <summary>A button a card suggests. The card can only request an action; the app decides whether it runs.</summary>
public abstract record CardAction(string Title)
{
    public CardActionStyle Style { get; init; }
    public bool Enabled { get; init; } = true;

    /// <summary>Creates a link to an <c>https</c> URL, which opens in a new browsing context without an opener.</summary>
    public static OpenUrlAction OpenUrl(string title, Uri url) => CardActionRules.Validate(new OpenUrlAction(title, url));

    /// <summary>Creates an action that runs the app's registered handler for <paramref name="verb"/> with a small payload.</summary>
    public static SubmitAction Submit(string title, string verb, IReadOnlyDictionary<string, string>? data = null) =>
        CardActionRules.Validate(new SubmitAction(title, verb,
            data?.ToImmutableDictionary(StringComparer.Ordinal) ?? ImmutableDictionary<string, string>.Empty.WithComparers(StringComparer.Ordinal)));
}

public sealed record OpenUrlAction(string Title, Uri Url) : CardAction(Title);

/// <summary><c>Action.Submit</c> or <c>Action.Execute</c>, reduced to a verb and string data.</summary>
public sealed record SubmitAction(string Title, string Verb, ImmutableDictionary<string, string> Data) : CardAction(Title);

public enum CardActionStyle
{
    Default,
    Positive,
    Destructive,
}

public enum ContainerStyle
{
    Default,
    Emphasis,
    Accent,
    Good,
    Attention,
    Warning,
}
