using TayOs.Cards;

namespace TayOs.Mail;

/// <summary>Cards that mail jobs save with their results. None has actions, so a card can't change a mailbox.</summary>
internal static class MailCards
{
    /// <summary>
    /// Builds a card, or returns null when its text can't be shown in a card or it couldn't be read back once saved, so the
    /// job's plain summaries stay its view.
    /// </summary>
    public static Card? TryCreate(Func<CardBuilder, CardBuilder> build)
    {
        try
        {
            var card = build(Card.Create()).Build();
            _ = CardWriter.Write(card);
            return card;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static JobResult WithCardIfAny(this JobResult result, Card? card) => card is null ? result : result.WithCard(card);
}
