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

public enum ContainerStyle
{
    Default,
    Emphasis,
    Accent,
    Good,
    Attention,
    Warning,
}
