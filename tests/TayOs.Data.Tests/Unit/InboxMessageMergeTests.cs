using Microsoft.AspNetCore.DataProtection;
using TayOs.Data;
using TayOs.Models;
using TayOs.Services;
using Xunit;

namespace TayOs.Tests;

/// <summary>Database-free <see cref="InboxMessageMerge"/> mapping and sync-batch decisions.</summary>
[Trait("Category", "Unit")]
public sealed class InboxMessageMergeTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    private readonly ProtectedCache _cache = new(new EphemeralDataProtectionProvider());

    [Fact]
    public void UnchangedContentKeepsItsClassificationAndVersion()
    {
        var protector = Preview("a");
        var record = Classified(InboxMessageMerge.Create(Owner, "personal", Message("a", "Invoice"), protector, Now));

        Assert.False(InboxMessageMerge.Merge(record, Message("a", "Invoice"), protector, Now.AddMinutes(1)));
        Assert.Equal((0, MailCategory.Reply, MailSuggestion.Keep), (record.ContentVersion, record.Attention, record.Suggestion));

        // A read-state change is an update but doesn't describe new content.
        Assert.True(InboxMessageMerge.Merge(record, Message("a", "Invoice") with { IsRead = true }, protector, Now.AddMinutes(2)));
        Assert.Equal((0, MailCategory.Reply, true), (record.ContentVersion, record.Attention, record.IsRead));
        Assert.Equal(Now.AddMinutes(2), record.UpdatedAtUtc);
    }

    public static TheoryData<string> ContentChanges => ["sender", "subject", "preview", "preview-removed"];

    [Theory]
    [MemberData(nameof(ContentChanges))]
    public void ChangedContentBumpsTheVersionAndClearsTheClassification(string change)
    {
        var protector = Preview("a");
        var record = Classified(InboxMessageMerge.Create(Owner, "personal", Message("a", "Invoice"), protector, Now));
        var updated = change switch
        {
            "sender" => Message("a", "Invoice") with { Sender = "someone-else@example.test" },
            "subject" => Message("a", "Invoice revised"),
            "preview" => Message("a", "Invoice") with { Preview = "New preview" },
            _ => Message("a", "Invoice") with { Preview = null }
        };

        Assert.True(InboxMessageMerge.Merge(record, updated, protector, Now));

        Assert.Equal(1, record.ContentVersion);
        Assert.Equal((null, null, null, null),
            (record.Attention, record.Suggestion, record.ClassificationRationale, record.ClassifiedAtUtc));
        Assert.Equal(updated.Preview ?? "", InboxStore.ReadPreview(_cache, Owner, "personal", "a", record.Preview));
    }

    [Fact]
    public void AnUnreadableSavedPreviewIsReplacedAndReclassified()
    {
        var protector = Preview("a");
        var record = Classified(InboxMessageMerge.Create(Owner, "personal", Message("a", "Invoice"), protector, Now));
        record.Preview = "not-ciphertext";
        Assert.Equal("", InboxStore.ReadPreview(_cache, Owner, "personal", "a", record.Preview));

        Assert.True(InboxMessageMerge.Merge(record, Message("a", "Invoice"), protector, Now));

        Assert.Equal((1, null), (record.ContentVersion, record.Attention));
        Assert.Equal("Preview of Invoice", InboxStore.ReadPreview(_cache, Owner, "personal", "a", record.Preview));
    }

    [Fact]
    public void PreviewsAreSavedProtectedForOneOwnerMailboxAndMessage()
    {
        var record = InboxMessageMerge.Create(Owner, "personal", Message("a", "Invoice"), Preview("a"), Now);

        Assert.DoesNotContain("Preview of Invoice", record.Preview);
        Assert.Equal((Owner, "personal", "a", Now), (record.OwnerId, record.MailboxAlias, record.ProviderMessageId, record.FirstSeenAtUtc));
        Assert.Equal("Preview of Invoice", InboxStore.ReadPreview(_cache, Owner, "personal", "a", record.Preview));
        Assert.Equal("", InboxStore.ReadPreview(_cache, Guid.NewGuid(), "personal", "a", record.Preview));
        Assert.Equal("", InboxStore.ReadPreview(_cache, Owner, "work", "a", record.Preview));
        Assert.Equal("", InboxStore.ReadPreview(_cache, Owner, "personal", "b", record.Preview));
    }

    [Fact]
    public void AFullSnapshotAddsUpdatesAndRemovesOnlyWhatChanged()
    {
        var existing = Saved(Message("same", "Same"), Message("read", "Read") with { ConversationId = "t1" },
            Message("edited", "Edited") with { ConversationId = "t2" }, Message("gone", "Gone"));

        var changes = Reconcile(existing, new InboxSyncBatch([Message("same", "Same"),
            Message("read", "Read") with { ConversationId = "t1", IsRead = true },
            Message("edited", "Edited again") with { ConversationId = "t2" }, Message("new", "New")], [], true, "cursor", false));

        Assert.Equal(["new"], changes.Added.Select(m => m.ProviderMessageId));
        Assert.Equal(["gone"], changes.Removed.Select(m => m.ProviderMessageId));
        Assert.Equal(2, changes.Updated);
        // A read-state change isn't new content, so only the edited, added and removed conversations changed.
        Assert.Equal(["m:gone", "m:new", "t:t2"], changes.ChangedThreads.Order(StringComparer.Ordinal));
        Assert.Equal((0, 1), (existing["same"].ContentVersion, existing["edited"].ContentVersion));
        Assert.Contains("new", existing.Keys);
    }

    [Fact]
    public void ADeltaRemovesOnlyTheMessagesItNames()
    {
        var existing = Saved(Message("a", "A"), Message("b", "B"));

        var changes = Reconcile(existing, new InboxSyncBatch([], ["b", "unknown"], false, "cursor", false));

        Assert.Empty(changes.Added);
        Assert.Equal(["b"], changes.Removed.Select(m => m.ProviderMessageId));
        Assert.Equal(["m:b"], changes.ChangedThreads);
    }

    [Fact]
    public void AMovedMessageChangesBothConversations()
    {
        var existing = Saved(Message("a", "A") with { ConversationId = "old" });

        var changes = Reconcile(existing, new InboxSyncBatch([Message("a", "A") with { ConversationId = "new" }], [], true, "cursor", false));

        Assert.Equal(1, changes.Updated);
        Assert.Equal(["t:new", "t:old"], changes.ChangedThreads.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void ChangedContentKeepsTheOwnersChoiceOnlyForTriagedMailInAReportedMailbox(bool triageReported, bool triaged, bool kept)
    {
        var existing = Saved(Message("a", "Invoice"));
        var record = existing["a"];
        (record.Attention, record.Suggestion, record.Triage) = (MailCategory.NeedsMe, MailSuggestion.Keep, triaged ? "protected" : null);

        Reconcile(existing, new InboxSyncBatch([Message("a", "Invoice revised")], [], true, "cursor", false), triageReported);

        Assert.Equal((1, kept ? MailCategory.NeedsMe : null, (MailSuggestion?)null), (record.ContentVersion, record.Attention, record.Suggestion));
    }

    private InboxBatchChanges Reconcile(Dictionary<string, InboxMessageRecord> existing, InboxSyncBatch batch, bool triageReported = false) =>
        InboxMessageMerge.Reconcile(Owner, "personal", existing, batch, Preview, Now.AddMinutes(1), triageReported);

    private Dictionary<string, InboxMessageRecord> Saved(params InboxMessage[] messages) =>
        messages.ToDictionary(m => m.Id, m => InboxMessageMerge.Create(Owner, "personal", m, Preview(m.Id), Now), StringComparer.Ordinal);

    private IDataProtector Preview(string messageId) => _cache.ForMailbox(Owner, "personal", "preview", messageId);

    private static InboxMessageRecord Classified(InboxMessageRecord record)
    {
        record.Attention = MailCategory.Reply;
        record.Suggestion = MailSuggestion.Keep;
        record.ClassificationRationale = "protected";
        record.ClassifiedAtUtc = Now;
        return record;
    }

    private static InboxMessage Message(string id, string subject) =>
        new(id, $"Sender {id} <{id}@example.test>", subject, Now, false, $"Preview of {subject}");
}
