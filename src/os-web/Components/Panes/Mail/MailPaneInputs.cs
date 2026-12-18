using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Services;
using static TayOs.Components.Panes.InboxPaneMapping;

namespace TayOs.Components.Panes.Mail;

internal static class MailPaneInputs
{
    internal static IServiceCollection AddMailPaneInputs(this IServiceCollection services)
    {
        services.TryAddSingleton<IMailPaneInbox, MailPaneInbox>();
        services.TryAddSingleton<CleanupPlanStore>();
        services.TryAddSingleton<CleanupInstructionStore>();
        services.TryAddSingleton<IMailPaneCleanup, MailPaneCleanup>();
        services.TryAddSingleton<IMailboxSelection, MailboxSelectionInput>();
        services.TryAddSingleton<IMailboxOperationStore, MailboxOperationService>();
        services.TryAddSingleton<IMailboxSelectionStore, MailboxSelectionStore>();
        services.TryAddSingleton<MailboxToolsFactory>();
        return services;
    }

    private sealed class MailboxSelectionInput(IMailboxSelectionStore selections, MailboxToolsFactory factory) : IMailboxSelection
    {
        public MailboxSelection? Load(Guid ownerId) => selections.Load(ownerId).SelectedAlias is { Length: > 0 } alias
            && !string.IsNullOrWhiteSpace(alias) ? Describe(ownerId, alias) : null;

        public MailboxSelection Select(Guid ownerId, string alias, DateTimeOffset selectedAtUtc)
        {
            selections.Save(ownerId, new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = selectedAtUtc });
            return Describe(ownerId, alias);
        }

        private MailboxSelection Describe(Guid ownerId, string alias) => new(alias, factory.Create(ownerId, alias).MailboxStatus());
    }

    private sealed class MailPaneInbox(IInboxStore store, IMessageEmbeddingStore? embeddings = null, EmbeddingSettings? settings = null)
        : IMailPaneInbox
    {
        private const int SimilarLimit = 10;

        public int PageSize => InboxQuery.PageSize;

        public bool SimilarityEnabled => embeddings is not null && settings is not null;

        public async Task<IReadOnlyList<PaneSimilarMessage>> FindSimilarAsync(Guid ownerId, string alias, string messageId, CancellationToken ct) =>
            !SimilarityEnabled ? []
            : (await embeddings!.FindSimilarMessagesAsync(ownerId, alias, messageId, SimilarLimit, ct))
                .Select(m => new PaneSimilarMessage(m.MessageId, m.Sender, m.Subject, m.ReceivedAtUtc, m.Similarity)).ToArray();

        public async Task<PaneInboxOverview> GetOverviewAsync(Guid ownerId, PaneInboxQuery query, CancellationToken ct)
        {
            var sort = query.Sort switch
            {
                PaneInboxSort.Newest => InboxSort.Newest,
                PaneInboxSort.Oldest => InboxSort.Oldest,
                PaneInboxSort.Sender => InboxSort.Sender,
                PaneInboxSort.Subject => InboxSort.Subject,
                _ => throw new ArgumentOutOfRangeException(nameof(query), query.Sort, "Unknown Inbox sort.")
            };
            var result = await store.GetOverviewAsync(ownerId, new InboxQuery(query.Mailbox, query.Search, query.UnreadOnly,
                sort, query.Limits.ToDictionary(pair => ToStoreGroup(pair.Key), pair => pair.Value)), ct);
            return new(result.Mailboxes.Select(ToPaneMailbox).ToArray(), result.Groups.Select(page => ToPanePage(page, page.Group switch
            {
                InboxGroup.NeedsYou => PaneInboxGroup.NeedsYou,
                InboxGroup.SuggestedCleanup => PaneInboxGroup.SuggestedCleanup,
                InboxGroup.LeftAlone => PaneInboxGroup.LeftAlone,
                _ => throw new InvalidOperationException($"Unknown Inbox group: {page.Group}.")
            })).ToArray(), result.NeedsYouTotal);
        }

        public Task<bool> SetHandledAsync(Guid ownerId, string alias, string messageId, bool handled, CancellationToken ct) =>
            store.SetHandledAsync(ownerId, alias, messageId, handled, ct);

        private static InboxGroup ToStoreGroup(PaneInboxGroup group) => group switch
        {
            PaneInboxGroup.NeedsYou => InboxGroup.NeedsYou,
            PaneInboxGroup.SuggestedCleanup => InboxGroup.SuggestedCleanup,
            PaneInboxGroup.LeftAlone => InboxGroup.LeftAlone,
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Unknown Inbox group.")
        };
    }

    private sealed class MailPaneCleanup(CleanupPlanStore store, CleanupInstructionStore instructions) : IMailPaneCleanup
    {
        public async Task<IReadOnlyList<PaneCleanupInstruction>> ListInstructionsAsync(Guid ownerId, string alias, CancellationToken ct) =>
            (await instructions.ListAsync(ownerId, alias, ct)).Select(i => new PaneCleanupInstruction(i.Id, i.MailboxAlias, i.Name, i.Text)).ToArray();

        public async Task<PaneCleanupInstructionResult> SaveInstructionAsync(Guid ownerId, string? alias, string name, string text,
            CancellationToken ct) => (await instructions.SaveAsync(ownerId, alias, name, text, ct)).Result switch
            {
                CleanupInstructionSaveResult.Saved => PaneCleanupInstructionResult.Saved,
                CleanupInstructionSaveResult.MailboxNotFound => PaneCleanupInstructionResult.MailboxNotFound,
                CleanupInstructionSaveResult.LimitReached => PaneCleanupInstructionResult.LimitReached,
                _ => PaneCleanupInstructionResult.Invalid
            };

        public Task<bool> DeleteInstructionAsync(Guid ownerId, Guid id, CancellationToken ct) => instructions.DeleteAsync(ownerId, id, ct);

        public async Task<PaneCleanupPlan?> GetLatestPlanAsync(Guid ownerId, string alias, CancellationToken ct) =>
            ToPanePlan(await store.GetLatestAsync(ownerId, alias, ct));

        public async Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid ownerId, Guid planId, string groupKey, bool keepSender, CancellationToken ct) =>
            ToPanePlan(await store.ExcludeGroupAsync(ownerId, planId, groupKey, keepSender, ct));

        public Task<bool> KeepSenderAsync(Guid ownerId, string alias, string messageId, CancellationToken ct) =>
            store.KeepSenderAsync(ownerId, alias, messageId, ct);

        public async Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(Guid ownerId, string alias, CancellationToken ct) =>
            (await store.ListPreferencesAsync(ownerId, alias, ct))
                .Select(p => new PaneSenderPreference(p.SenderKey, p.KeepAlways, p.Learned, p.Approved, p.Declined)).ToArray();

        public Task<bool> ForgetSenderAsync(Guid ownerId, string alias, string sender, CancellationToken ct) =>
            store.ForgetSenderAsync(ownerId, alias, sender, ct);

        public Task<int> ResetPreferencesAsync(Guid ownerId, string alias, CancellationToken ct) =>
            store.ResetPreferencesAsync(ownerId, alias, ct);

        private static PaneCleanupPlan? ToPanePlan(CleanupPlanView? plan) => plan is null ? null
            : new(plan.Id, plan.MailboxAlias, plan.Status switch
            {
                CleanupPlanStatus.Prepared => PaneCleanupStatus.Prepared,
                CleanupPlanStatus.Confirmed => PaneCleanupStatus.Confirmed,
                CleanupPlanStatus.Applying => PaneCleanupStatus.Applying,
                CleanupPlanStatus.Applied => PaneCleanupStatus.Applied,
                _ => PaneCleanupStatus.Expired
            }, plan.ExpiresAtUtc, plan.Digest, plan.Omitted, plan.Groups.Select(group => new PaneCleanupGroup(group.Key, group.Sender,
                group.Subject, CleanupGrouping.DestinationLabel(group.DestinationId), group.Count, group.Excluded, group.Moved,
                group.Skipped, group.Failed, group.Unknown, group.MatchReason)).ToArray(), plan.Source == CleanupPlanSource.Agent);
    }
}
