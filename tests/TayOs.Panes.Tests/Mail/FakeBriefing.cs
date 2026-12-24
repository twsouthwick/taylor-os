using TayOs.Components.Panes;
using TayOs.Components.Panes.Mail;
using TayOs.Models;
using Xunit;

namespace TayOs.Panes.Tests.Mail;

internal sealed class FakeBriefing(Guid ownerId = default) : IInboxBriefingInputs
{
    private static readonly DateTimeOffset Now = new(2026, 3, 9, 8, 0, 0, TimeSpan.Zero);
    public List<(Guid, string, string)> Originals { get; } = [];
    public List<(Guid, string)> Reads { get; } = [];
    public List<(int Offset, int Count)> PageReads { get; } = [];
    public List<BriefingEdit> Edits { get; } = [];
    public InboxTriageStatus? Triage { get; set; }

    public InboxBriefing Briefing { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Now,
        [
            new("needs", 1, "Finance", "Budget", BriefingSection.NeedsYou, BriefingSection.NeedsYou, "Sign budget.",
                "You were asked to sign.", [new("Review budget")], false) { FolderName = "Projects" },
            new("fyi", 1, "Store", "Order", BriefingSection.Fyi, BriefingSection.Fyi, "Shipped.", "", [], true),
            new("junk", 1, "Deals", "Promo", BriefingSection.Junk, BriefingSection.Junk, "Sale.", "", [], true)
        ], [new("Shipping", "The order is on its way.", ["fyi"])], 0);

    public PaneCleanupPlan Plan { get; private set; } = new(Guid.NewGuid(), "outlook-1", PaneCleanupStatus.Prepared, Now.AddMinutes(10),
        "digest", 0, [
            new("f", "Store", "Order", "Move to Archive", 1, false, 0, 0, 0, 0) { SourceFolderName = "Receipts" },
            new("j", "Deals", "Promo", "Move to Deleted Items", 1, false, 0, 0, 0, 0)
            {
                Unsubscribe = new(OneClickUnsubscribeStatus.Available, "deals.example.test", false, null)
            }
        ]);

    public Task<IReadOnlyList<PaneInboxMailbox>> MailboxesAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PaneInboxMailbox>>([
            new("outlook-1", "Work", "Outlook", Now, null, false, false, true),
            new("gmail-1", "Personal", "Gmail", Now, null, false, false)
        ]);

    public Task<InboxBriefing?> ReadAsync(string alias, CancellationToken ct)
    {
        Reads.Add((ownerId, alias));
        return Task.FromResult<InboxBriefing?>(alias == "outlook-1" ? Briefing : null);
    }

    public Task<InboxTriageStatus?> TriageStatusAsync(string alias, CancellationToken ct) => Task.FromResult(Triage);

    public Task<InboxDigestSummary?> ReadDigestAsync(string alias, CancellationToken ct) =>
        Task.FromResult<InboxDigestSummary?>(alias == "outlook-1"
            ? new(Briefing.Automatic, Briefing.Messages.Count, Briefing.Messages.Count(m => m.Section == BriefingSection.Fyi),
                Briefing.Messages.Count(m => m.Section == BriefingSection.Junk)) : null);

    public Task<InboxBriefing?> ReadAutomaticPageAsync(string alias, int offset, int count, CancellationToken ct)
    {
        PageReads.Add((offset, count));
        return Task.FromResult<InboxBriefing?>(alias == "outlook-1"
            ? Briefing with { Messages = Briefing.Messages.Skip(offset).Take(count).ToArray() } : null);
    }

    public Task<bool> SetTriageConsentAsync(string alias, Guid disclosedGrant, bool enabled, CancellationToken ct)
    {
        if (Triage?.GrantRevision != disclosedGrant) return Task.FromResult(false);
        Triage = Triage with { Enabled = enabled, WaitingForSync = enabled, RequiresRenewal = false };
        return Task.FromResult(true);
    }

    public Task<BriefingOriginal?> ReadOriginalAsync(string alias, BriefingMessage message, CancellationToken ct)
    {
        Originals.Add((ownerId, alias, message.Id));
        return Task.FromResult<BriefingOriginal?>(new("Synthetic <preview>", "https://outlook.office.com/mail/inbox/id/test"));
    }

    public Task<bool> UpdateAsync(string alias, Guid revision, BriefingEdit edit, CancellationToken ct)
    {
        Edits.Add(edit);
        return Task.FromResult(true);
    }

    public Task<PaneCleanupPlan?> ReadPlanAsync(string alias, Guid planId, CancellationToken ct) =>
        Task.FromResult<PaneCleanupPlan?>(alias == Plan.MailboxAlias && planId == Plan.Id ? Plan : null);

    public Task<PaneCleanupPlan?> SelectAsync(string alias, Guid planId, string key, bool selected, CancellationToken ct)
    {
        Assert.Equal(("outlook-1", Plan.Id, "j", false), (alias, planId, key, selected));
        Plan = Plan with { Digest = "updated-digest", Groups = [Plan.Groups[0], Plan.Groups[1] with { Excluded = true }] };
        return Task.FromResult<PaneCleanupPlan?>(Plan);
    }

    public Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string key, bool selected, CancellationToken ct)
    {
        Assert.Equal(("outlook-1", Plan.Id, "j"), (alias, planId, key));
        var junk = Plan.Groups[1];
        Plan = Plan with
        {
            Digest = selected ? "unsubscribe-digest" : "digest",
            Groups = [Plan.Groups[0], junk with { Unsubscribe = junk.Unsubscribe! with { Selected = selected } }]
        };
        return Task.FromResult<PaneCleanupPlan?>(Plan);
    }
}
