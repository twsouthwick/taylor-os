using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Cards;
using TayOs.Services;

namespace TayOs.Panes.Tests;

/// <summary>Saved job cards and a registered verb handler for the panes that show job results.</summary>
internal static class JobCards
{
    public const string Verb = "test.follow-up";

    /// <summary>Card JSON that fails validation because its text holds HTML.</summary>
    public const string Invalid = """{"type":"AdaptiveCard","version":"1.5","body":[{"type":"TextBlock","text":"<b>Unsafe</b>"}]}""";

    public static string Json(string heading, string verb = Verb) => CardWriter.Write(Card.Create()
        .Text(heading, heading: true)
        .Facts(new Fact("Messages", "5"))
        .ActionSet(CardAction.Submit($"Run {heading}", verb, new Dictionary<string, string> { ["id"] = heading }))
        .Build());

    public static RecordingHandler AddHandler(BunitContext ui, Guid owner)
    {
        var handler = new RecordingHandler();
        ui.AddCurrentUser(owner);
        ui.Services.AddScoped<ICardActionHandler>(_ => handler);
        return handler;
    }

    internal sealed class RecordingHandler : ICardActionHandler
    {
        public List<CardActionRequest> Requests { get; } = [];
        public string Verb => JobCards.Verb;

        public Task<CardActionResult> RunAsync(ITayOsUser user, CardActionRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(CardActionResult.Done($"Followed up on {request.Data["id"]}"));
        }
    }
}
