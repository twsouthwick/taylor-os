using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using TayOs.Images;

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

/// <summary>
/// An image from one of the owner's connected accounts. Card JSON holds only its slot; <see cref="Source"/> is set only when
/// the JSON is read with the <see cref="CardImages"/> the app saved for exactly that JSON. In any other card, such as one a
/// model wrote, the slot shows <see cref="AltText"/> and nothing else.
/// </summary>
public sealed record AccountImage(AccountImageReference? Source, string AltText, ImageSize Size = ImageSize.Auto) : CardElement
{
    internal int Slot { get; init; } = -1;

    /// <summary>An optional https link that selecting the image opens, as Adaptive Cards' <c>selectAction</c>.</summary>
    public OpenUrlAction? SelectAction { get; init; }
}

/// <summary>
/// The account images a saved card's slots refer to, bound to the card's exact JSON by its SHA-256 digest. Only
/// <see cref="CardWriter.Save"/> creates them, so card JSON from anywhere else can't borrow them.
/// </summary>
public sealed record CardImages(string CardDigest, IReadOnlyList<AccountImageReference> Images)
{
    public const int MaxImages = 16;

    internal static string Digest(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    /// <summary>Whether these images were saved for exactly <paramref name="json"/>.</summary>
    public bool Matches(string json) =>
        json is not null && Images is { Count: > 0 and <= MaxImages } && CardDigest is { Length: 64 }
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(CardDigest), Encoding.ASCII.GetBytes(Digest(json)));
}

/// <summary>A card's JSON and the account images its slots refer to, if any.</summary>
public sealed record SavedCard(string Json, CardImages? Images);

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
