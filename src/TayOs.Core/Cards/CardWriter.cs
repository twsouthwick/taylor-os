using System.Text;
using System.Text.Json;
using TayOs.Images;

namespace TayOs.Cards;

/// <summary>
/// Writes a card as Adaptive Card 1.5 JSON, so a job can save a card it built with <see cref="CardBuilder"/>.
/// <see cref="CardParser.Parse"/> reads the JSON back into an equivalent card.
/// </summary>
public static class CardWriter
{
    /// <exception cref="ArgumentException">
    /// The card only has fallback text, holds an element this writer can't save, or its JSON exceeds <see cref="CardParser.MaxJsonBytes"/>.
    /// </exception>
    public static string Write(Card card) => Save(card).Json;

    /// <summary>
    /// Writes <paramref name="card"/> and collects its account images. The JSON holds each image's slot and alt text only;
    /// the references go in <see cref="SavedCard.Images"/>, bound to that exact JSON.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The card only has fallback text, holds an element this writer can't save, an account image without a source or more
    /// than <see cref="CardImages.MaxImages"/> of them, or its JSON exceeds <see cref="CardParser.MaxJsonBytes"/>.
    /// </exception>
    public static SavedCard Save(Card card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.UsesFallback)
            throw new ArgumentException("A card that only has fallback text can't be saved.", nameof(card));

        var images = new List<AccountImageReference>();
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "AdaptiveCard");
            writer.WriteString("version", "1.5");
            if (card.FallbackText is { } fallbackText)
                writer.WriteString("fallbackText", fallbackText);
            WriteElements(writer, "body", card.Body, images);
            writer.WriteEndObject();
        }

        // The parser rejects larger cards, so saving one would only hide it.
        if (buffer.Length > CardParser.MaxJsonBytes)
            throw new ArgumentException($"The card's JSON exceeds {CardParser.MaxJsonBytes} bytes.", nameof(card));

        var json = Encoding.UTF8.GetString(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return new(json, images.Count == 0 ? null : new CardImages(CardImages.Digest(json), images.ToArray()));
    }

    private static void WriteElements(Utf8JsonWriter writer, string name, IEnumerable<CardElement> elements,
        List<AccountImageReference> images)
    {
        writer.WriteStartArray(name);
        foreach (var element in elements)
        {
            writer.WriteStartObject();
            switch (element)
            {
                case TextBlock text:
                    writer.WriteString("type", "TextBlock");
                    writer.WriteString("text", text.Text);
                    if (text.Heading)
                        writer.WriteString("style", "heading");
                    if (text.Subtle)
                        writer.WriteBoolean("isSubtle", true);
                    break;
                case FactSet facts:
                    writer.WriteString("type", "FactSet");
                    writer.WriteStartArray("facts");
                    foreach (var fact in facts.Facts)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("title", fact.Title);
                        writer.WriteString("value", fact.Value);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    break;
                case Container container:
                    writer.WriteString("type", "Container");
                    WriteContainerStyle(writer, container.Style);
                    WriteElements(writer, "items", container.Items, images);
                    break;
                case ActionSet set:
                    writer.WriteString("type", "ActionSet");
                    WriteActions(writer, set.Actions);
                    break;
                case ColumnSet columns:
                    writer.WriteString("type", "ColumnSet");
                    writer.WriteStartArray("columns");
                    foreach (var column in columns.Columns)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "Column");
                        if (column.Width.IsAuto)
                            writer.WriteString("width", "auto");
                        else
                            writer.WriteNumber("width", column.Width.Weight);
                        WriteContainerStyle(writer, column.Style);
                        WriteElements(writer, "items", column.Items, images);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    break;
                case Table table:
                    writer.WriteString("type", "Table");
                    if (!table.FirstRowAsHeader)
                        writer.WriteBoolean("firstRowAsHeader", false);
                    if (!table.ShowGridLines)
                        writer.WriteBoolean("showGridLines", false);
                    writer.WriteStartArray("rows");
                    foreach (var row in table.Rows)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "TableRow");
                        writer.WriteStartArray("cells");
                        foreach (var cell in row.Cells)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("type", "TableCell");
                            WriteElements(writer, "items", cell.Items, images);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    break;
                case RichTextBlock richText:
                    writer.WriteString("type", "RichTextBlock");
                    writer.WriteStartArray("inlines");
                    foreach (var run in richText.Inlines)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "TextRun");
                        writer.WriteString("text", run.Text);
                        if (run.Strong)
                            writer.WriteString("weight", "bolder");
                        if (run.Emphasis)
                            writer.WriteBoolean("italic", true);
                        if (run.Strikethrough)
                            writer.WriteBoolean("strikethrough", true);
                        if (run.Underline)
                            writer.WriteBoolean("underline", true);
                        if (run.Code)
                            writer.WriteString("fontType", "monospace");
                        if (run.Subtle)
                            writer.WriteBoolean("isSubtle", true);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    break;
                case Image image:
                    writer.WriteString("type", "Image");
                    writer.WriteString("url", image.Url.OriginalString);
                    writer.WriteString("altText", image.AltText);
                    if (image.Size != ImageSize.Auto)
                        writer.WriteString("size", image.Size.ToString().ToLowerInvariant());
                    break;
                case AccountImage accountImage:
                    if (accountImage.Source is not { } source)
                        throw new ArgumentException("An account image without a source can't be saved.", nameof(elements));
                    if (images.Count >= CardImages.MaxImages)
                        throw new ArgumentException($"A card holds at most {CardImages.MaxImages} account images.", nameof(elements));
                    writer.WriteString("type", CardParser.AccountImageType);
                    writer.WriteNumber("slot", images.Count);
                    writer.WriteString("altText", accountImage.AltText);
                    if (accountImage.Size != ImageSize.Auto)
                        writer.WriteString("size", accountImage.Size.ToString().ToLowerInvariant());
                    if (accountImage.SelectAction is { } select)
                    {
                        writer.WritePropertyName("selectAction");
                        WriteAction(writer, select);
                    }
                    images.Add(source);
                    break;
                default:
                    throw new ArgumentException($"The card element {element.GetType().Name} can't be saved.", nameof(elements));
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteContainerStyle(Utf8JsonWriter writer, ContainerStyle style)
    {
        if (style != ContainerStyle.Default)
            writer.WriteString("style", style.ToString().ToLowerInvariant());
    }

    private static void WriteActions(Utf8JsonWriter writer, IEnumerable<CardAction> actions)
    {
        writer.WriteStartArray("actions");
        foreach (var action in actions)
            WriteAction(writer, action);
        writer.WriteEndArray();
    }

    private static void WriteAction(Utf8JsonWriter writer, CardAction action)
    {
        writer.WriteStartObject();
        switch (action)
        {
            case OpenUrlAction open:
                writer.WriteString("type", "Action.OpenUrl");
                writer.WriteString("title", open.Title);
                writer.WriteString("url", open.Url.OriginalString);
                break;
            case SubmitAction submit:
                writer.WriteString("type", "Action.Execute");
                writer.WriteString("title", submit.Title);
                writer.WriteString("verb", submit.Verb);
                if (submit.Data.Count > 0)
                {
                    writer.WriteStartObject("data");
                    foreach (var (key, value) in submit.Data.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                        writer.WriteString(key, value);
                    writer.WriteEndObject();
                }
                break;
            default:
                throw new ArgumentException($"The card action {action.GetType().Name} can't be saved.", nameof(action));
        }
        if (action.Style != CardActionStyle.Default)
            writer.WriteString("style", action.Style.ToString().ToLowerInvariant());
        if (!action.Enabled)
            writer.WriteBoolean("isEnabled", false);
        writer.WriteEndObject();
    }
}
