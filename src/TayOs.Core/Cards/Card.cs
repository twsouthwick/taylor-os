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

/// <summary>Side-by-side columns that stack when the card is narrow.</summary>
public sealed record ColumnSet(ImmutableArray<Column> Columns) : CardElement;
public sealed record Column(ImmutableArray<CardElement> Items, ColumnWidth Width, ContainerStyle Style = ContainerStyle.Default);

/// <summary>A column's share of the row: sized to its content, or a positive weight of the remaining space.</summary>
public readonly record struct ColumnWidth
{
    public const double MaxWeight = 1000;

    private ColumnWidth(double weight) => Weight = weight;

    /// <summary>The column's relative weight, or 0 when it's sized to its content.</summary>
    public double Weight { get; }
    public bool IsAuto => Weight == 0;

    public static ColumnWidth Auto => default;
    public static ColumnWidth Stretch => new(1);

    public static ColumnWidth Weighted(double weight) => double.IsFinite(weight) && weight is > 0 and <= MaxWeight
        ? new(weight)
        : throw new ArgumentOutOfRangeException(nameof(weight), $"A column weight is greater than 0 and at most {MaxWeight}.");
}

/// <summary>A grid of cells. When <see cref="FirstRowAsHeader"/> is set, the first row renders as column headers.</summary>
public sealed record Table(ImmutableArray<TableRow> Rows, bool FirstRowAsHeader = true, bool ShowGridLines = true) : CardElement;
public sealed record TableRow(ImmutableArray<TableCell> Cells);
public sealed record TableCell(ImmutableArray<CardElement> Items);

/// <summary>A paragraph of text runs. Each run supports the same limited Markdown as <see cref="TextBlock"/>.</summary>
public sealed record RichTextBlock(ImmutableArray<TextRun> Inlines) : CardElement;

public sealed record TextRun(string Text)
{
    public bool Strong { get; init; }
    public bool Emphasis { get; init; }
    public bool Strikethrough { get; init; }
    public bool Underline { get; init; }
    /// <summary>Monospace text, shown as code without Markdown.</summary>
    public bool Code { get; init; }
    public bool Subtle { get; init; }
}

/// <summary>
/// An image from an <c>https</c> source. It loads only when <see cref="CardImagePolicy"/> allows its host or routes it
/// through a proxy; otherwise, or if it fails to load, its <see cref="AltText"/> is shown instead.
/// </summary>
public sealed record Image(Uri Url, string AltText, ImageSize Size = ImageSize.Auto) : CardElement;

public enum ImageSize
{
    Auto,
    Stretch,
    Small,
    Medium,
    Large,
}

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
