using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TayOs.Cards;

public enum CardFailure
{
    InvalidJson,
    InvalidCard,
    UnsupportedVersion,
    UnsupportedElement,
    TooLarge,
    TooDeep,
    TooManyElements,
    HtmlNotAllowed,
    UnsafeUrl,
    InvalidAction,
    InvalidActionData,
    MissingAltText,
}

public abstract record CardParseResult
{
    private CardParseResult() { }

    public sealed record Success(Card Card) : CardParseResult;
    public sealed record Failure(CardFailure Reason) : CardParseResult;
}

public static partial class CardParser
{
    public const int MaxJsonBytes = 64 * 1024;
    public const int MaxJsonDepth = 40;
    public const int MaxElementDepth = 16;
    public const int MaxElements = 128;

    /// <summary>The element type of an account image slot, which only <see cref="CardWriter"/> writes.</summary>
    internal const string AccountImageType = "TayOs.AccountImage";

    /// <summary>
    /// Parses a card. Account image slots resolve only when <paramref name="images"/> were saved for exactly this JSON;
    /// otherwise, as in every card a model writes, they show their alt text.
    /// </summary>
    public static CardParseResult Parse(string json, CardImages? images)
    {
        var result = Parse(json);
        return result is CardParseResult.Success { Card: var card } && images is not null && images.Matches(json)
            ? new CardParseResult.Success(new Card(Resolve(card.Body, images), card.FallbackText, card.UsesFallback))
            : result;
    }

    private static ImmutableArray<CardElement> Resolve(ImmutableArray<CardElement> elements, CardImages images) =>
        [.. elements.Select(element => element switch
        {
            AccountImage { Slot: var slot } image when slot >= 0 && slot < images.Images.Count
                => image with { Source = images.Images[slot] },
            Container container => container with { Items = Resolve(container.Items, images) },
            ColumnSet columns => columns with
            {
                Columns = [.. columns.Columns.Select(column => column with { Items = Resolve(column.Items, images) })]
            },
            Table table => table with
            {
                Rows = [.. table.Rows.Select(row => row with
                {
                    Cells = [.. row.Cells.Select(cell => cell with { Items = Resolve(cell.Items, images) })]
                })]
            },
            _ => element,
        })];

    public static CardParseResult Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxJsonBytes || Encoding.UTF8.GetByteCount(json) > MaxJsonBytes)
            return new CardParseResult.Failure(CardFailure.TooLarge);

        try
        {
            var utf8 = new UTF8Encoding(false, true).GetBytes(json);
            var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxJsonDepth + 1 });
            while (reader.Read())
            {
                if ((reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
                    && reader.CurrentDepth >= MaxJsonDepth)
                    Reject(CardFailure.TooDeep);
            }

            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions
            {
                MaxDepth = MaxJsonDepth,
                AllowDuplicateProperties = false,
            });
            return new CardParseResult.Success(ReadCard(document.RootElement));
        }
        catch (JsonException)
        {
            return new CardParseResult.Failure(CardFailure.InvalidJson);
        }
        catch (EncoderFallbackException)
        {
            return new CardParseResult.Failure(CardFailure.InvalidJson);
        }
        catch (RejectedCard error)
        {
            return new CardParseResult.Failure(error.Reason);
        }
    }

    private static Card ReadCard(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || ReadString(root, "type") != "AdaptiveCard")
            Reject(CardFailure.InvalidCard);

        var version = ReadString(root, "version");
        if (!Version.TryParse(version, out var parsed) || parsed.Major < 1 || parsed.Build != -1 || version != parsed.ToString(2))
            throw new RejectedCard(CardFailure.UnsupportedVersion);

        var fallbackText = ReadText(root, "fallbackText", required: false);
        var count = -1; // Exclude the card itself.
        CountTypedNodes(root, ref count);
        if (parsed.Major != 1 || parsed.Minor > 5)
            return FallbackCard(fallbackText, CardFailure.UnsupportedVersion);

        var body = ReadElements(root, "body", 1, required: false);
        if (body is not { } elements)
            return FallbackCard(fallbackText, CardFailure.UnsupportedElement);

        // Card-level actions render after the body, like a trailing action set.
        var actions = ReadActions(root, required: false);
        return new Card(actions.IsEmpty ? elements : elements.Add(new ActionSet(actions)), fallbackText);
    }

    private static Card FallbackCard(string? fallbackText, CardFailure failure) =>
        !string.IsNullOrWhiteSpace(fallbackText) ? new Card([], fallbackText, usesFallback: true) : throw new RejectedCard(failure);

    // Include typed nodes in ignored properties and unselected fallbacks in the input budget. Columns, rows, cells
    // and inlines count even when they omit their type, because each one renders.
    private static void CountTypedNodes(JsonElement value, ref int count)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (property.NameEquals("type") && ++count > MaxElements)
                    Reject(CardFailure.TooManyElements);

                if (property.Value.ValueKind == JsonValueKind.Array && StructuralArrays.Contains(property.Name))
                {
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if ((item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out _)) && ++count > MaxElements)
                            Reject(CardFailure.TooManyElements);
                    }
                }

                CountTypedNodes(property.Value, ref count);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                CountTypedNodes(item, ref count);
        }
    }

    private static ImmutableArray<CardElement>? ReadElements(JsonElement parent, string name, int depth, bool required = true)
    {
        if (!parent.TryGetProperty(name, out var array) && !required)
            return [];

        if (array.ValueKind != JsonValueKind.Array)
            Reject(CardFailure.InvalidCard);

        var elements = ImmutableArray.CreateBuilder<CardElement>();
        var unsupported = false;
        foreach (var item in array.EnumerateArray())
        {
            var (element, needsParentFallback) = ReadElement(item, depth);
            unsupported |= needsParentFallback;
            if (element is not null)
                elements.Add(element);
        }

        return unsupported ? null : elements.ToImmutable();
    }

    private static readonly FrozenSet<string> StructuralArrays = new[] { "columns", "rows", "cells", "inlines" }.ToFrozenSet(StringComparer.Ordinal);

    private static (CardElement? Element, bool NeedsParentFallback) ReadElement(JsonElement value, int depth)
    {
        if (depth > MaxElementDepth)
            Reject(CardFailure.TooDeep);

        if (value.ValueKind != JsonValueKind.Object || ReadString(value, "type") is not { Length: > 0 } type)
            throw new RejectedCard(CardFailure.InvalidCard);

        // Resolve fallback at the same render depth; raw JSON depth separately bounds chains.
        (CardElement? Element, bool NeedsParentFallback)? fallback = null;
        if (value.TryGetProperty("fallback", out var candidate))
        {
            fallback = candidate.ValueKind switch
            {
                JsonValueKind.Object => ReadElement(candidate, depth),
                JsonValueKind.String when candidate.ValueEquals("drop") => (null, false),
                _ => throw new RejectedCard(CardFailure.InvalidCard),
            };
        }

        var element = ReadElementBody(value, type, depth);
        if (value.TryGetProperty("requires", out var requires))
        {
            if (requires.ValueKind != JsonValueKind.Object)
                Reject(CardFailure.InvalidCard);

            // This renderer does not advertise optional feature capabilities.
            if (requires.EnumerateObject().Any())
                element = null;
        }

        if (element is null)
            return fallback ?? (null, true);

        return (ReadBool(value, "isVisible", defaultValue: true) ? element : null, false);
    }

    private static CardElement? ReadElementBody(JsonElement value, string type, int depth) => type switch
    {
        "TextBlock" => new TextBlock(ReadText(value, "text")!, ReadString(value, "style") == "heading",
            ReadBool(value, "isSubtle")),
        "FactSet" => ReadFacts(value),
        "Container" => ReadElements(value, "items", depth + 1) is { } items
            ? new Container(items, ReadContainerStyle(value))
            : null,
        "ActionSet" => new ActionSet(ReadActions(value, required: true)),
        "ColumnSet" => ReadColumnSet(value, depth),
        "Table" => ReadTable(value, depth),
        "RichTextBlock" => ReadRichText(value),
        "Image" => ReadImage(value),
        AccountImageType => ReadAccountImage(value),
        _ => null,
    };

    private static ContainerStyle ReadContainerStyle(JsonElement value) => ReadString(value, "style") switch
    {
        "emphasis" => ContainerStyle.Emphasis,
        "accent" => ContainerStyle.Accent,
        "good" => ContainerStyle.Good,
        "attention" => ContainerStyle.Attention,
        "warning" => ContainerStyle.Warning,
        _ => ContainerStyle.Default,
    };

    // Every column is validated before an unsupported one, with no fallback of its own, sends the set to its fallback.
    private static ColumnSet? ReadColumnSet(JsonElement value, int depth)
    {
        var columns = ImmutableArray.CreateBuilder<Column>();
        var unsupported = false;
        foreach (var part in ReadParts(value, "columns", "Column"))
        {
            if (ReadPart(part, "Column", depth, ref unsupported) is { } column && ReadBool(column.Part, "isVisible", defaultValue: true))
                columns.Add(new Column(column.Items, ReadColumnWidth(column.Part), ReadContainerStyle(column.Part)));
        }

        return unsupported ? null : new ColumnSet(columns.ToImmutable());
    }

    /// <summary>
    /// Reads a column's or cell's items. If they're unsupported, the part's own <c>fallback</c> replaces or drops it;
    /// without one, <paramref name="unsupported"/> is set so the parent element falls back.
    /// </summary>
    private static (JsonElement Part, ImmutableArray<CardElement> Items)? ReadPart(JsonElement part, string type, int depth, ref bool unsupported)
    {
        // Read the fallback first so it's validated even when it isn't used, as elements' fallbacks are.
        var hasFallback = part.TryGetProperty("fallback", out var candidate);
        var fallbackUnsupported = false;
        (JsonElement Part, ImmutableArray<CardElement> Items)? fallback = null;
        if (hasFallback)
        {
            fallback = candidate.ValueKind switch
            {
                JsonValueKind.Object when ReadString(candidate, "type") is null || ReadString(candidate, "type") == type
                    => ReadPart(candidate, type, depth, ref fallbackUnsupported),
                JsonValueKind.String when candidate.ValueEquals("drop") => null,
                _ => throw new RejectedCard(CardFailure.InvalidCard),
            };
        }

        if (ReadElements(part, "items", depth + 1, required: false) is { } items)
            return (part, items);

        unsupported |= !hasFallback || fallbackUnsupported;
        return fallback;
    }

    private static ColumnWidth ReadColumnWidth(JsonElement column)
    {
        if (!column.TryGetProperty("width", out var width))
            return ColumnWidth.Stretch;

        var text = width.ValueKind switch
        {
            JsonValueKind.Number => width.GetRawText(),
            JsonValueKind.String => ReadString(column, "width")!.Trim(),
            _ => throw new RejectedCard(CardFailure.InvalidCard),
        };
        if (text == "auto" || text.EndsWith("px", StringComparison.Ordinal))
            return ColumnWidth.Auto;

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var weight)
            && double.IsFinite(weight) && weight is > 0 and <= ColumnWidth.MaxWeight
            ? ColumnWidth.Weighted(weight)
            : ColumnWidth.Stretch;
    }

    private static Table? ReadTable(JsonElement value, int depth)
    {
        // Column definitions only carry widths, which this renderer leaves to the browser.
        ReadParts(value, "columns", "TableColumnDefinition");

        var rows = ImmutableArray.CreateBuilder<TableRow>();
        var unsupported = false;
        foreach (var row in ReadParts(value, "rows", "TableRow"))
        {
            var cells = ImmutableArray.CreateBuilder<TableCell>();
            foreach (var part in ReadParts(row, "cells", "TableCell"))
            {
                if (ReadPart(part, "TableCell", depth, ref unsupported) is { } cell)
                    cells.Add(new TableCell(cell.Items));
            }

            rows.Add(new TableRow(cells.ToImmutable()));
        }

        return unsupported ? null : new Table(rows.ToImmutable(), ReadBool(value, "firstRowAsHeader", defaultValue: true),
            ReadBool(value, "showGridLines", defaultValue: true));
    }

    private static List<JsonElement> ReadParts(JsonElement parent, string name, string type)
    {
        if (!parent.TryGetProperty(name, out var array))
            return [];
        if (array.ValueKind != JsonValueKind.Array)
            Reject(CardFailure.InvalidCard);

        var parts = new List<JsonElement>();
        foreach (var part in array.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object || ReadString(part, "type") is { } actual && actual != type)
                Reject(CardFailure.InvalidCard);
            parts.Add(part);
        }

        return parts;
    }

    private static RichTextBlock? ReadRichText(JsonElement value)
    {
        if (!value.TryGetProperty("inlines", out var array) || array.ValueKind != JsonValueKind.Array)
            Reject(CardFailure.InvalidCard);

        var runs = ImmutableArray.CreateBuilder<TextRun>();
        var unsupported = false;
        foreach (var inline in array.EnumerateArray())
        {
            if (inline.ValueKind == JsonValueKind.String)
            {
                runs.Add(new TextRun(ReadInlineString(inline)));
                continue;
            }

            if (inline.ValueKind != JsonValueKind.Object || ReadString(inline, "type") is not { } type)
                throw new RejectedCard(CardFailure.InvalidCard);
            // An unknown inline makes the block unsupported, so the element's fallback applies once the rest is validated.
            if (type != "TextRun")
            {
                unsupported = true;
                continue;
            }

            runs.Add(new TextRun(ReadText(inline, "text")!)
            {
                Strong = ReadString(inline, "weight") == "bolder",
                Emphasis = ReadBool(inline, "italic"),
                Strikethrough = ReadBool(inline, "strikethrough"),
                Underline = ReadBool(inline, "underline"),
                Code = ReadString(inline, "fontType") == "monospace",
                Subtle = ReadBool(inline, "isSubtle"),
            });
        }

        return unsupported ? null : new RichTextBlock(runs.ToImmutable());
    }

    private static string ReadInlineString(JsonElement inline)
    {
        string text;
        try
        {
            text = inline.GetString()!;
        }
        catch (InvalidOperationException)
        {
            throw new RejectedCard(CardFailure.InvalidJson);
        }

        return ContainsHtml(text) ? throw new RejectedCard(CardFailure.HtmlNotAllowed) : text;
    }

    private static Image ReadImage(JsonElement value)
    {
        if (ReadString(value, "url") is not { } url)
            throw new RejectedCard(CardFailure.InvalidCard);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var source) || !CardActionRules.IsAllowedUrl(source))
            Reject(CardFailure.UnsafeUrl);
        if (ReadText(value, "altText", required: false) is not { } altText || string.IsNullOrWhiteSpace(altText))
            throw new RejectedCard(CardFailure.MissingAltText);

        return new Image(source, altText, ReadImageSize(value));
    }

    private static ImageSize ReadImageSize(JsonElement value) => ReadString(value, "size") switch
    {
        "stretch" => ImageSize.Stretch,
        "small" => ImageSize.Small,
        "medium" => ImageSize.Medium,
        "large" => ImageSize.Large,
        _ => ImageSize.Auto,
    };

    // The JSON holds only a slot, so a model can write one but never choose which image it shows.
    private static AccountImage ReadAccountImage(JsonElement value)
    {
        if (!value.TryGetProperty("slot", out var slot) || slot.ValueKind != JsonValueKind.Number
            || !slot.TryGetInt32(out var index) || index < 0 || index >= CardImages.MaxImages)
            throw new RejectedCard(CardFailure.InvalidCard);
        if (ReadText(value, "altText", required: false) is not { } altText || string.IsNullOrWhiteSpace(altText))
            throw new RejectedCard(CardFailure.MissingAltText);

        return new AccountImage(null, altText, ReadImageSize(value)) { Slot = index, SelectAction = ReadSelectAction(value) };
    }

    // Only a link can be an image's selectAction; any other supported action, or one that falls back to nothing, is dropped.
    private static OpenUrlAction? ReadSelectAction(JsonElement value)
    {
        if (!value.TryGetProperty("selectAction", out var action))
            return null;
        return ReadAction(action) as OpenUrlAction;
    }

    private static ImmutableArray<CardAction> ReadActions(JsonElement parent, bool required)
    {
        if (!parent.TryGetProperty("actions", out var array))
            return required ? throw new RejectedCard(CardFailure.InvalidCard) : [];
        if (array.ValueKind != JsonValueKind.Array)
            Reject(CardFailure.InvalidCard);

        var actions = ImmutableArray.CreateBuilder<CardAction>();
        foreach (var item in array.EnumerateArray())
        {
            if (ReadAction(item) is { } action)
                actions.Add(action);
        }

        return actions.Count > CardActionRules.MaxActionsPerSet
            ? throw new RejectedCard(CardFailure.TooManyElements)
            : actions.ToImmutable();
    }

    // An unsupported action uses its fallback action or is dropped; it never replaces the card.
    private static CardAction? ReadAction(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || ReadString(value, "type") is not { Length: > 0 } type)
            throw new RejectedCard(CardFailure.InvalidCard);

        CardAction? fallback = null;
        if (value.TryGetProperty("fallback", out var candidate))
        {
            fallback = candidate.ValueKind switch
            {
                JsonValueKind.Object => ReadAction(candidate),
                JsonValueKind.String when candidate.ValueEquals("drop") => null,
                _ => throw new RejectedCard(CardFailure.InvalidCard),
            };
        }

        var action = ReadActionBody(value, type);
        if (value.TryGetProperty("requires", out var requires))
        {
            if (requires.ValueKind != JsonValueKind.Object)
                Reject(CardFailure.InvalidCard);
            if (requires.EnumerateObject().Any())
                action = null;
        }

        return action is null ? fallback : action with
        {
            Enabled = ReadBool(value, "isEnabled", defaultValue: true),
            Style = ReadString(value, "style") switch
            {
                "positive" => CardActionStyle.Positive,
                "destructive" => CardActionStyle.Destructive,
                _ => CardActionStyle.Default,
            },
        };
    }

    private static CardAction? ReadActionBody(JsonElement value, string type)
    {
        switch (type)
        {
            case "Action.OpenUrl":
                var title = ReadActionTitle(value);
                var url = ReadString(value, "url");
                return url is not null && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && CardActionRules.IsAllowedUrl(parsed)
                    ? new OpenUrlAction(title, parsed)
                    : throw new RejectedCard(CardFailure.UnsafeUrl);
            case "Action.Submit" or "Action.Execute":
                // Without a verb there is nothing the app could register, so the action falls back.
                if (ReadString(value, "verb") is not { } verb)
                    return null;
                if (!CardActionRules.IsValidVerb(verb))
                    Reject(CardFailure.InvalidAction);
                return new SubmitAction(ReadActionTitle(value), verb, ReadData(value));
            default:
                return null;
        }
    }

    private static string ReadActionTitle(JsonElement value) =>
        ReadText(value, "title", required: false) is { } title && !string.IsNullOrWhiteSpace(title)
            ? title
            : throw new RejectedCard(CardFailure.InvalidAction);

    private static ImmutableDictionary<string, string> ReadData(JsonElement value)
    {
        var data = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        if (!value.TryGetProperty("data", out var payload))
            return data.ToImmutable();
        if (payload.ValueKind != JsonValueKind.Object)
            Reject(CardFailure.InvalidActionData);

        try
        {
            foreach (var property in payload.EnumerateObject())
                ReadDataEntry(property, data);
        }
        catch (InvalidOperationException)
        {
            // Escaped Unicode in names and strings is decoded lazily when read.
            throw new RejectedCard(CardFailure.InvalidJson);
        }

        return data.ToImmutable();
    }

    private static void ReadDataEntry(JsonProperty property, ImmutableDictionary<string, string>.Builder data)
    {
        if (data.Count == CardActionRules.MaxDataEntries || !CardActionRules.IsValidDataKey(property.Name))
            Reject(CardFailure.InvalidActionData);

        var entry = property.Value.ValueKind switch
        {
            JsonValueKind.String => property.Value.GetString(),
            JsonValueKind.Number => property.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
        if (entry is null || !CardActionRules.IsValidDataValue(entry))
            Reject(CardFailure.InvalidActionData);
        data.Add(property.Name, entry);
    }

    private static FactSet ReadFacts(JsonElement value)
    {
        if (!value.TryGetProperty("facts", out var array) || array.ValueKind != JsonValueKind.Array)
            Reject(CardFailure.InvalidCard);

        var facts = ImmutableArray.CreateBuilder<Fact>();
        foreach (var fact in array.EnumerateArray())
        {
            if (fact.ValueKind != JsonValueKind.Object)
                Reject(CardFailure.InvalidCard);
            facts.Add(new Fact(ReadText(fact, "title")!, ReadText(fact, "value")!));
        }

        return new FactSet(facts.ToImmutable());
    }

    private static bool ReadBool(JsonElement value, string name, bool defaultValue = false) =>
        !value.TryGetProperty(name, out var property) ? defaultValue : property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new RejectedCard(CardFailure.InvalidCard),
        };

    private static string? ReadText(JsonElement value, string name, bool required = true)
    {
        var text = ReadString(value, name);
        if (text is null && required)
            Reject(CardFailure.InvalidCard);
        if (text is not null && ContainsHtml(text))
            Reject(CardFailure.HtmlNotAllowed);
        return text;
    }

    private static string? ReadString(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property))
            return null;
        if (property.ValueKind != JsonValueKind.String)
            Reject(CardFailure.InvalidCard);

        try
        {
            return property.GetString();
        }
        catch (InvalidOperationException)
        {
            // System.Text.Json decodes escaped Unicode lazily when a string is read.
            throw new RejectedCard(CardFailure.InvalidJson);
        }
    }

    internal static bool ContainsHtml(string text) => HtmlOpener().IsMatch(text);

    [GeneratedRegex("<(?:[a-zA-Z]|/|!|\\?)", RegexOptions.NonBacktracking)]
    private static partial Regex HtmlOpener();

    [DoesNotReturn]
    private static void Reject(CardFailure reason) => throw new RejectedCard(reason);

    private sealed class RejectedCard(CardFailure reason) : Exception
    {
        public CardFailure Reason { get; } = reason;
    }
}
