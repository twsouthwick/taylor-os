using System.Collections.Immutable;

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

            if (element is Container container)
                CheckBounds(container.Items, depth + 1, ref count);
            else if (element is ActionSet set && (count += set.Actions.Length) > CardParser.MaxElements)
                throw new InvalidOperationException("The card exceeds the supported depth or element count.");
        }
    }

    private static string ValidateText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (CardParser.ContainsHtml(text))
            throw new ArgumentException("Card text must not contain HTML.", nameof(text));

        return text;
    }
}
