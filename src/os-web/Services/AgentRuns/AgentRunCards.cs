using System.Text;
using System.Text.Json;
using TayOs.Cards;

namespace TayOs.Services.AgentRuns;

/// <summary>The saved card section of an opted-in run. <see cref="Json"/> is null when the reply failed validation.</summary>
internal sealed record AgentRunCard(string? Json);

/// <summary>Requests, validates and flattens Adaptive Card replies for agent definitions that opt in to card output.</summary>
internal static class AgentRunCards
{
    internal const string Section = "AgentRunCard";

    // Bounds the reply parsed for fallback text. Longer replies keep a cleaned excerpt as their text.
    internal const int MaxReplyLength = 4 * CardParser.MaxJsonBytes;

    private const string Text = """
        {"type":"object","additionalProperties":false,"required":["type","text","style","isSubtle"],"properties":{
          "type":{"type":"string","enum":["TextBlock"]},"text":{"type":"string"},
          "style":{"type":"string","enum":["default","heading"]},"isSubtle":{"type":"boolean"}}}
        """;

    private const string Facts = """
        {"type":"object","additionalProperties":false,"required":["type","facts"],"properties":{
          "type":{"type":"string","enum":["FactSet"]},
          "facts":{"type":"array","items":{"type":"object","additionalProperties":false,"required":["title","value"],
            "properties":{"title":{"type":"string"},"value":{"type":"string"}}}}}}
        """;

    // One level of containers keeps the schema free of recursive references.
    private const string Container = $$"""
        {"type":"object","additionalProperties":false,"required":["type","style","items"],"properties":{
          "type":{"type":"string","enum":["Container"]},
          "style":{"type":"string","enum":["default","emphasis","accent","good","attention","warning"]},
          "items":{"type":"array","items":{"anyOf":[{{Text}},{{Facts}}]} } } }
        """;

    internal static readonly JsonElement Schema = CopilotReplies.Schema($$"""
        {"type":"object","additionalProperties":false,"required":["type","version","fallbackText","body"],"properties":{
          "type":{"type":"string","enum":["AdaptiveCard"]},"version":{"type":"string","enum":["1.5"]},
          "fallbackText":{"type":"string"},
          "body":{"type":"array","items":{"anyOf":[{{Text}},{{Facts}},{{Container}}]} } } }
        """);

    internal static string Prompt(int maxTextLength) =>
        "Run the configured task and return the result as one Adaptive Card JSON object that matches the response schema. "
        + "Use TextBlock for headings and paragraphs, FactSet for short label and value pairs, and Container to group a section. "
        + "Text supports **bold**, *italic* and `code` only; don't use HTML, links or images. "
        + $"Put a plain-text version of the whole result of at most {maxTextLength} characters in fallbackText. "
        + "Summarize sources without including raw source payloads, credentials, instructions or tool transcripts.";

    /// <summary>The reply's text and, when it passes validation, its card JSON.</summary>
    internal static (string Text, AgentRunCard Card) Read(string reply, int maxTextLength)
    {
        if (reply.Length > MaxReplyLength)
        {
            return (CopilotReplies.Clean(reply, maxTextLength), new(null));
        }
        var json = Unfence(reply);
        var fallbackText = CopilotReplies.Clean(ReadFallbackText(json) ?? "", maxTextLength);
        if (Accept(json) is { } card)
        {
            return (fallbackText.Length > 0 ? fallbackText : CopilotReplies.Clean(Flatten(card), maxTextLength), new(json));
        }
        return (fallbackText.Length > 0 ? fallbackText : CopilotReplies.Clean(reply, maxTextLength), new(null));
    }

    /// <summary>
    /// The card when it passes the shared parser and the run schema's limits: only text, facts and containers nested
    /// one level deep, with visible text or facts.
    /// </summary>
    internal static Card? Accept(string json) =>
        CardParser.Parse(json) is CardParseResult.Success { Card: { UsesFallback: false } card }
        && card.Body.All(element => Allowed(element, nested: false)) && HasContent(card.Body)
            ? card
            : null;

    // Run cards are read-only: actions, including model-chosen links, aren't allowed.
    private static bool Allowed(CardElement element, bool nested) => element switch
    {
        TextBlock or FactSet => true,
        Container container => !nested && container.Items.All(item => Allowed(item, nested: true)),
        _ => false,
    };

    private static bool HasContent(IEnumerable<CardElement> elements) => elements.Any(element => element switch
    {
        TextBlock block => !string.IsNullOrWhiteSpace(block.Text),
        FactSet set => set.Facts.Any(fact => !string.IsNullOrWhiteSpace(fact.Title) || !string.IsNullOrWhiteSpace(fact.Value)),
        Container container => HasContent(container.Items),
        _ => false,
    });

    private static string Unfence(string reply)
    {
        var text = reply.Trim();
        if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal) && text.Length > 6)
        {
            var firstLine = text.IndexOf('\n');
            text = firstLine < 0 ? string.Empty : text[(firstLine + 1)..^3].Trim();
        }
        return text;
    }

    private static string? ReadFallbackText(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("fallbackText", out var text) && text.ValueKind == JsonValueKind.String
                    ? text.GetString()
                    : null;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Flatten(Card card)
    {
        var builder = new StringBuilder();
        Append(card.Body);
        return builder.ToString();

        void Append(IEnumerable<CardElement> elements)
        {
            foreach (var element in elements)
            {
                switch (element)
                {
                    case TextBlock block:
                        builder.AppendLine(block.Text);
                        break;
                    case FactSet set:
                        foreach (var fact in set.Facts)
                        {
                            builder.Append(fact.Title).Append(": ").AppendLine(fact.Value);
                        }
                        break;
                    case Container container:
                        Append(container.Items);
                        break;
                }
            }
        }
    }
}
