using System.Text.Json;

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
    public static string Write(Card card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.UsesFallback)
            throw new ArgumentException("A card that only has fallback text can't be saved.", nameof(card));

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "AdaptiveCard");
            writer.WriteString("version", "1.5");
            if (card.FallbackText is { } fallbackText)
                writer.WriteString("fallbackText", fallbackText);
            WriteElements(writer, "body", card.Body);
            writer.WriteEndObject();
        }

        // The parser rejects larger cards, so saving one would only hide it.
        if (buffer.Length > CardParser.MaxJsonBytes)
            throw new ArgumentException($"The card's JSON exceeds {CardParser.MaxJsonBytes} bytes.", nameof(card));

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteElements(Utf8JsonWriter writer, string name, IEnumerable<CardElement> elements)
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
                    if (container.Style != ContainerStyle.Default)
                        writer.WriteString("style", container.Style.ToString().ToLowerInvariant());
                    WriteElements(writer, "items", container.Items);
                    break;
                case ActionSet set:
                    writer.WriteString("type", "ActionSet");
                    WriteActions(writer, set.Actions);
                    break;
                default:
                    throw new ArgumentException($"The card element {element.GetType().Name} can't be saved.", nameof(elements));
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static void WriteActions(Utf8JsonWriter writer, IEnumerable<CardAction> actions)
    {
        writer.WriteStartArray("actions");
        foreach (var action in actions)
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
                    throw new ArgumentException($"The card action {action.GetType().Name} can't be saved.", nameof(actions));
            }
            if (action.Style != CardActionStyle.Default)
                writer.WriteString("style", action.Style.ToString().ToLowerInvariant());
            if (!action.Enabled)
                writer.WriteBoolean("isEnabled", false);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }
}
