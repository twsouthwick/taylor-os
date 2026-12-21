using TayOs.Cards;

namespace TayOs.Components.Panes;

/// <summary>
/// Reads the Adaptive Card JSON a job saved with its result or recommendations. A missing or invalid card reads as null so
/// the caller shows its plain fallback. Keep one instance per pane or component: it reuses the parsed card while the JSON is
/// unchanged, so a re-render keeps the card's action status.
/// </summary>
public sealed class StoredCards
{
    private const int MaxCached = 64;
    private readonly Dictionary<string, Card?> _cards = new(StringComparer.Ordinal);

    public Card? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        if (_cards.TryGetValue(json, out var cached))
            return cached;
        if (_cards.Count >= MaxCached)
            _cards.Clear();

        var card = CardParser.Parse(json) is CardParseResult.Success { Card: var parsed } ? parsed : null;
        _cards[json] = card;
        return card;
    }
}
