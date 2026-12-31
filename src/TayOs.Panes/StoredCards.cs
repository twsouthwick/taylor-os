using System.Text.Json;
using TayOs.Cards;

namespace TayOs.Components.Panes;

/// <summary>
/// Reads the Adaptive Card JSON a job saved with its result or recommendations. A missing or invalid card reads as null so
/// the caller shows its plain fallback. Keep one instance per pane or component and call <see cref="NextRender"/> before
/// each render's reads: a card read in the previous render keeps its parsed model, so a re-render keeps the card's action
/// state, and cards no longer shown are released.
/// </summary>
public sealed class StoredCards
{
    private Dictionary<string, Card?> _current = new(StringComparer.Ordinal);
    private Dictionary<string, Card?> _previous = new(StringComparer.Ordinal);

    /// <summary>Starts a render: cards that aren't read again before the next call are released.</summary>
    public void NextRender()
    {
        (_previous, _current) = (_current, _previous);
        _current.Clear();
    }

    /// <summary>
    /// Reads a saved card. Its account image slots show their images only when <paramref name="images"/> were saved with
    /// exactly this JSON; otherwise they show their alt text.
    /// </summary>
    public Card? Read(string? json, CardImages? images = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        // Two items can save the same JSON with different images, so the images are part of the key.
        var key = images is null ? json : json + "\n" + JsonSerializer.Serialize(images);
        if (_current.TryGetValue(key, out var card))
            return card;

        if (!_previous.TryGetValue(key, out card))
            card = CardParser.Parse(json, images) is CardParseResult.Success { Card: var parsed } ? parsed : null;
        _current[key] = card;
        return card;
    }
}
