using Microsoft.Extensions.DependencyInjection;
using TayOs.Accounts;
using TayOs.Mail;
using TayOs.Services;

namespace TayOs.Provider.Test;

internal sealed class TestMailLink : IFeatureProvider<IAccountFeatureContext>
{
    public ValueTask AddFeaturesAsync(IAccountFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        if (context.ProviderRow<TestAccountBinding>() is { } binding)
        {
            var mail = new TestMail(binding.User, context.Services.GetRequiredService<TimeProvider>());
            context.Bind<IInboxChangesFeature>(() => mail);
            context.Bind<IMessageBodyFeature>(() => mail);
        }
        return next();
    }
}

internal sealed class TestMail(ITayOsUser user, TimeProvider clock) : IInboxChangesFeature, IMessageBodyFeature
{
    private static readonly (string Id, string Sender, string Subject, string Preview, string Body, int HoursAgo, bool IsRead)[] Fixtures =
    [
        ("demo-checklist", "Riley Chen <riley@example.test>", "Sample: Demo checklist",
            "Could you run through the dashboard before the demo?",
            "Could you run through the dashboard before the demo? Open Mail, read a message, then switch to Calendar to check the schedule.", 1, false),
        ("design-notes", "Morgan Lee <morgan@example.test>", "Sample: Design notes",
            "The revised mockups are ready for our next review.",
            "The revised mockups are ready for our next review. I moved the status label next to the heading so it's easier to scan.", 4, true),
        ("lunch-club", "Jamie Patel <jamie@example.test>", "Sample: Lunch club",
            "We're trying a new picnic spot this week.",
            "We're trying a new picnic spot this week. Meet by the courtyard at noon and bring a lunch if you'd like to join.", 25, false)
    ];

    public async Task<InboxChanges> ReadChangesAsync(string? cursor, bool entireInbox, CancellationToken ct)
    {
        await TestAccounts.RequireAvailableAsync(user, TestFeature.Mail, ct);
        var now = Hour();
        return new([.. Fixtures.Select(item => new InboxMessage(item.Id, item.Sender, item.Subject,
            now.AddHours(-item.HoursAgo), item.IsRead, item.Preview))], [], "sample-inbox", HasMore: false, IsFullSnapshot: true);
    }

    public async Task<ConversationMessage> ReadBodyAsync(string messageId, ProviderRequestCheck authorize, CancellationToken ct)
    {
        await authorize(ct);
        await TestAccounts.RequireAvailableAsync(user, TestFeature.Mail, ct);
        foreach (var item in Fixtures)
        {
            if (item.Id == messageId)
                return new(item.Id, Hour().AddHours(-item.HoursAgo), item.Sender, item.Subject, item.Body);
        }
        throw new AccountProviderException(AccountProviderFailure.NotFound);
    }

    private DateTimeOffset Hour()
    {
        var now = clock.GetUtcNow();
        return new(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
    }
}
