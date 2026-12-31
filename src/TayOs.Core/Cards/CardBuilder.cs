using System.Collections.Immutable;
using TayOs.Images;

namespace TayOs.Cards;

public sealed class CardBuilder
{
    private readonly ImmutableArray<CardElement>.Builder _body = ImmutableArray.CreateBuilder<CardElement>();

    internal CardBuilder() { }

    public CardBuilder Text(string text, bool heading = false, bool subtle = false)
    {
        _body.Add(new TextBlock(ValidateText(text), heading, subtle));
        return this;
    }

    public CardBuilder Facts(params Fact[] facts)
    {
        foreach (var fact in facts)
        {
            ValidateText(fact.Title);
            ValidateText(fact.Value);
        }

        _body.Add(new FactSet([.. facts]));
        return this;
    }

    public CardBuilder Container(CardBuilder items, ContainerStyle style = ContainerStyle.Default)
    {
        if (!Enum.IsDefined(style))
            throw new ArgumentOutOfRangeException(nameof(style));

        _body.Add(new Container(items._body.ToImmutable(), style));
        return this;
    }

    /// <summary>Adds a row of suggested actions. Links must use https; submit verbs run only through registered handlers.</summary>
    public CardBuilder ActionSet(params CardAction[] actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        if (actions.Length is 0 or > CardActionRules.MaxActionsPerSet)
            throw new ArgumentOutOfRangeException(nameof(actions), $"An action set has 1 to {CardActionRules.MaxActionsPerSet} actions.");

        foreach (var action in actions)
            CardActionRules.Validate(action);

        _body.Add(new ActionSet([.. actions]));
        return this;
    }

    /// <summary>Adds equal-width columns, which stack when the card is narrow.</summary>
    public CardBuilder Columns(params CardBuilder[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return Columns([.. columns.Select(column => (column, ColumnWidth.Stretch))]);
    }

    /// <summary>Adds columns sized to their content (<see cref="ColumnWidth.Auto"/>) or by relative weight.</summary>
    public CardBuilder Columns(params (CardBuilder Items, ColumnWidth Width)[] columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        _body.Add(new ColumnSet([.. columns.Select(column =>
        {
            ArgumentNullException.ThrowIfNull(column.Items);
            return new Column(column.Items._body.ToImmutable(), column.Width);
        })]));
        return this;
    }

    /// <summary>Adds a table of plain-text cells whose first row is the column headers.</summary>
    public CardBuilder Table(IReadOnlyList<string> headers, params IReadOnlyList<string>[] rows)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(rows);
        _body.Add(new Table([.. new[] { headers }.Concat(rows).Select(row =>
        {
            ArgumentNullException.ThrowIfNull(row);
            return new TableRow([.. row.Select(text => new TableCell([new TextBlock(ValidateText(text))]))]);
        })]));
        return this;
    }

    public CardBuilder RichText(params TextRun[] inlines)
    {
        ArgumentNullException.ThrowIfNull(inlines);
        foreach (var run in inlines)
        {
            ArgumentNullException.ThrowIfNull(run);
            ValidateText(run.Text);
        }

        _body.Add(new RichTextBlock([.. inlines]));
        return this;
    }

    /// <summary>Adds an image from an <c>https</c> source, which loads only when the app's image policy allows it.</summary>
    public CardBuilder Image(Uri url, string altText, ImageSize size = ImageSize.Auto)
    {
        if (!CardActionRules.IsAllowedUrl(url))
            throw new ArgumentException("Card images must be absolute https URLs without credentials.", nameof(url));
        if (string.IsNullOrWhiteSpace(ValidateText(altText)))
            throw new ArgumentException("Card images need alt text.", nameof(altText));
        if (!Enum.IsDefined(size))
            throw new ArgumentOutOfRangeException(nameof(size));

        _body.Add(new Image(url, altText, size));
        return this;
    }

    /// <summary>
    /// Adds one of the owner's account images. Save the card with <see cref="CardWriter.Save"/> to keep the reference; the
    /// card's JSON holds only a slot, the reference's alt text and <paramref name="selectAction"/>, an optional https link
    /// that selecting the image opens.
    /// </summary>
    public CardBuilder AccountImage(AccountImageReference source, ImageSize size = ImageSize.Auto, OpenUrlAction? selectAction = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!Enum.IsDefined(size))
            throw new ArgumentOutOfRangeException(nameof(size));
        if (selectAction is not null)
            CardActionRules.Validate(selectAction);

        _body.Add(new AccountImage(source, ValidateText(source.AltText), size) { SelectAction = selectAction });
        return this;
    }

    public Card Build(string? fallbackText = null)
    {
        if (fallbackText is not null)
            ValidateText(fallbackText);

        var body = _body.ToImmutable();
        var count = 0;
        CheckBounds(body, 1, ref count);
        return new Card(body, fallbackText);
    }

    private static void CheckBounds(ImmutableArray<CardElement> elements, int depth, ref int count)
    {
        foreach (var element in elements)
        {
            if (depth > CardParser.MaxElementDepth || ++count > CardParser.MaxElements)
                throw new InvalidOperationException("The card exceeds the supported depth or element count.");

            switch (element)
            {
                case Container container:
                    CheckBounds(container.Items, depth + 1, ref count);
                    break;
                case ActionSet set:
                    Count(ref count, set.Actions.Length);
                    break;
                case ColumnSet columns:
                    foreach (var column in columns.Columns)
                    {
                        Count(ref count, 1);
                        CheckBounds(column.Items, depth + 1, ref count);
                    }
                    break;
                case Table table:
                    foreach (var row in table.Rows)
                    {
                        Count(ref count, 1 + row.Cells.Length);
                        foreach (var cell in row.Cells)
                            CheckBounds(cell.Items, depth + 1, ref count);
                    }
                    break;
                case RichTextBlock text:
                    Count(ref count, text.Inlines.Length);
                    break;
                case AccountImage { SelectAction: not null }:
                    Count(ref count, 1);
                    break;
            }
        }
    }

    private static void Count(ref int count, int added)
    {
        if ((count += added) > CardParser.MaxElements)
            throw new InvalidOperationException("The card exceeds the supported depth or element count.");
    }

    private static string ValidateText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (CardParser.ContainsHtml(text))
            throw new ArgumentException("Card text must not contain HTML.", nameof(text));

        return text;
    }
}
