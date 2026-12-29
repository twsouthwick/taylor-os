using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TayOs.Data;
using TayOs.Mail;
using TayOs.Models;
using TayOs.Services;
using static TayOs.Components.Panes.InboxPaneMapping;

namespace TayOs.Components.Panes.Mail;

internal static class MailPaneInputs
{
    internal static IServiceCollection AddMailPaneInputs(this IServiceCollection services)
    {
        if (!services.HasJob(MailJobKinds.SyncInbox))
            return services;
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IAssistanceUsage, MailAssistanceUsage>());
        return services.AddPaneView<MailPaneView>();
    }

    private sealed class MailAssistanceUsage(IServiceProvider services) : IAssistanceUsage
    {
        public IReadOnlyList<ChangeTopic> ChangeTopics => [ChangeTopic.Account(), MailChangeTopics.Inbox()];

        public async Task<string?> ReadReasonAsync(ITayOsUser user, IntegrationProvider provider, CancellationToken ct)
        {
            if (user.Features.Get<IUserMail>() is not { } mail)
                return null;

            var chat = provider.Capabilities.Contains(typeof(IChatClient));
            var embeddings = provider.Capabilities.Any(typeof(IEmbeddingGenerator).IsAssignableFrom);
            if (!chat && !embeddings)
                return null;

            foreach (var mailbox in await mail.Briefings.MailboxesAsync(ct))
            {
                if (!mailbox.CanReadMail)
                    continue;
                if (chat && await mail.Triage.StatusAsync(mailbox.Alias, ct) is { Enabled: true })
                    return "Automatic Inbox triage needs this service.";
                if (embeddings && mailbox.LastSuccessAtUtc is not null &&
                    services.GetKeyedService<AccountProviderMetadata>(mailbox.Provider)?.Features.Get<MailThreadSource>() is not null)
                    return "The semantic Inbox index for your synced mail needs this service.";
            }
            return null;
        }
    }

    internal sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public async ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            await next();
            Inputs.Attach(context.Host, context.Services);
        }
    }

    private static class Inputs
    {
        internal static void Attach(ITayOsUser user, IServiceProvider services)
        {
            if (user.Features.Get<IUserMail>() is { } mail)
            {
                var settings = services.GetRequiredService<ConnectedAccountSettings>();
                user.Features.Set<IMailPaneInbox>(new MailPaneInbox(mail.Inbox, settings, mail.Similarity));
                user.Features.Set<IMailPaneCleanup>(new MailPaneCleanup(mail.CleanupPlans, mail.CleanupInstructions));
                user.Features.Set<IMailboxSelection>(new MailboxSelectionInput(mail.Selection, new MailboxToolsFactory(mail.Operations)));
                user.Features.Set<IInboxBriefingInputs>(new InboxBriefingPaneInputs(mail.Briefings, mail.Content,
                    mail.CleanupPlans, mail.Triage, user, settings, user.Jobs));
            }
        }
    }

    private sealed class MailboxSelectionInput(IMailboxSelectionStore selections, MailboxToolsFactory factory) : IMailboxSelection
    {
        public async Task<MailboxSelection?> LoadAsync(CancellationToken ct) =>
            (await selections.LoadAsync(ct)).SelectedAlias is { Length: > 0 } alias
                && !string.IsNullOrWhiteSpace(alias) ? Describe(alias) : null;

        public async Task<MailboxSelection> SelectAsync(string alias, DateTimeOffset selectedAtUtc, CancellationToken ct)
        {
            await selections.SaveAsync(new MailboxSelectionState { SelectedAlias = alias, UpdatedAtUtc = selectedAtUtc }, ct);
            return Describe(alias);
        }

        private MailboxSelection Describe(string alias) => new(alias, factory.Create(alias).MailboxStatus());
    }

    private sealed class MailPaneInbox(IMailInbox store, ConnectedAccountSettings accounts, IMessageSimilarity? similarity = null)
        : IMailPaneInbox
    {
        private const int SimilarLimit = 10;

        public int PageSize => InboxQuery.PageSize;

        public bool SimilarityEnabled => similarity?.Enabled == true;

        public async Task<IReadOnlyList<PaneSimilarMessage>> FindSimilarAsync(string alias, string messageId, CancellationToken ct) =>
            !SimilarityEnabled ? []
            : (await similarity!.FindSimilarMessagesAsync(alias, messageId, SimilarLimit, ct))
                .Select(m => new PaneSimilarMessage(m.MessageId, m.Sender, m.Subject, m.ReceivedAtUtc, m.Similarity)).ToArray();

        public async Task<PaneInboxOverview> GetOverviewAsync(PaneInboxQuery query, CancellationToken ct)
        {
            var sort = query.Sort switch
            {
                PaneInboxSort.Newest => InboxSort.Newest,
                PaneInboxSort.Oldest => InboxSort.Oldest,
                PaneInboxSort.Sender => InboxSort.Sender,
                PaneInboxSort.Subject => InboxSort.Subject,
                _ => throw new ArgumentOutOfRangeException(nameof(query), query.Sort, "Unknown Inbox sort.")
            };
            var result = await store.GetOverviewAsync(new InboxQuery(query.Mailbox, query.Search, query.UnreadOnly,
                sort, query.Limits.ToDictionary(pair => ToStoreGroup(pair.Key), pair => pair.Value))
            {
                InboxLimit = query.InboxLimit ?? InboxQuery.PageSize
            }, ct);
            return new(ToPaneMailboxes(result.Mailboxes, accounts),
                result.Groups.Select(page => ToPanePage(page, ToPaneGroup(page.Group))).ToArray(), result.NeedsYouTotal)
            {
                Inbox = new(result.Inbox.Total, result.Inbox.Messages.Select(ToPaneMessage).ToArray())
            };
        }

        public async Task<PaneInboxSelection?> GetMessageAsync(string alias, string messageId, CancellationToken ct) =>
            await store.GetMessageAsync(alias, messageId, ct) is { } message
                ? new(ToPaneGroup(message.Group), ToPaneMessage(message))
                : null;

        private static PaneInboxGroup ToPaneGroup(InboxGroup group) => group switch
        {
            InboxGroup.NeedsYou => PaneInboxGroup.NeedsYou,
            InboxGroup.SuggestedCleanup => PaneInboxGroup.SuggestedCleanup,
            InboxGroup.LeftAlone => PaneInboxGroup.LeftAlone,
            _ => throw new InvalidOperationException($"Unknown Inbox group: {group}.")
        };

        public Task<bool> SetHandledAsync(string alias, string messageId, bool handled, CancellationToken ct) =>
            store.SetHandledAsync(alias, messageId, handled, ct);

        private static InboxGroup ToStoreGroup(PaneInboxGroup group) => group switch
        {
            PaneInboxGroup.NeedsYou => InboxGroup.NeedsYou,
            PaneInboxGroup.SuggestedCleanup => InboxGroup.SuggestedCleanup,
            PaneInboxGroup.LeftAlone => InboxGroup.LeftAlone,
            _ => throw new ArgumentOutOfRangeException(nameof(group), group, "Unknown Inbox group.")
        };
    }

    private sealed class MailPaneCleanup(ICleanupPlans store, ICleanupInstructions instructions) : IMailPaneCleanup
    {
        public async Task<IReadOnlyList<PaneCleanupInstruction>> ListInstructionsAsync(string alias, CancellationToken ct) =>
            (await instructions.ListAsync(alias, ct)).Select(i => new PaneCleanupInstruction(i.Id, i.MailboxAlias, i.Name, i.Text)).ToArray();

        public async Task<PaneCleanupInstructionResult> SaveInstructionAsync(string? alias, string name, string text,
            CancellationToken ct) => (await instructions.SaveAsync(alias, name, text, ct)).Result switch
            {
                CleanupInstructionSaveResult.Saved => PaneCleanupInstructionResult.Saved,
                CleanupInstructionSaveResult.MailboxNotFound => PaneCleanupInstructionResult.MailboxNotFound,
                CleanupInstructionSaveResult.LimitReached => PaneCleanupInstructionResult.LimitReached,
                _ => PaneCleanupInstructionResult.Invalid
            };

        public Task<bool> DeleteInstructionAsync(Guid id, CancellationToken ct) => instructions.DeleteAsync(id, ct);

        public async Task<PaneCleanupPlan?> GetLatestPlanAsync(string alias, CancellationToken ct) =>
            ToPanePlan(await store.GetLatestAsync(alias, ct));

        public async Task<PaneCleanupPlan?> ExcludeGroupAsync(Guid planId, string groupKey, bool keepSender, CancellationToken ct) =>
            ToPanePlan(await store.ExcludeGroupAsync(planId, groupKey, keepSender, ct));

        public async Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string groupKey, bool selected,
            CancellationToken ct) =>
            ToPanePlan(await store.SetUnsubscribeSelectedAsync(alias, planId, groupKey, selected, ct));

        public Task<bool> KeepSenderAsync(string alias, string messageId, CancellationToken ct) =>
            store.KeepSenderAsync(alias, messageId, ct);

        public async Task<IReadOnlyList<PaneSenderPreference>> ListPreferencesAsync(string alias, CancellationToken ct) =>
            (await store.ListPreferencesAsync(alias, ct))
                .Select(p => new PaneSenderPreference(p.SenderKey, p.KeepAlways, p.Learned, p.Approved, p.Declined)).ToArray();

        public Task<bool> ForgetSenderAsync(string alias, string sender, CancellationToken ct) =>
            store.ForgetSenderAsync(alias, sender, ct);

        public Task<int> ResetPreferencesAsync(string alias, CancellationToken ct) =>
            store.ResetPreferencesAsync(alias, ct);

        internal static PaneCleanupPlan? ToPanePlan(CleanupPlanView? plan) => plan is null ? null
            : new(plan.Id, plan.MailboxAlias, plan.Status switch
            {
                CleanupPlanStatus.Prepared => PaneCleanupStatus.Prepared,
                CleanupPlanStatus.Confirmed => PaneCleanupStatus.Confirmed,
                CleanupPlanStatus.Applying => PaneCleanupStatus.Applying,
                CleanupPlanStatus.Applied => PaneCleanupStatus.Applied,
                _ => PaneCleanupStatus.Expired
            }, plan.ExpiresAtUtc, plan.Digest, plan.Omitted, plan.Groups.Select(group => new PaneCleanupGroup(group.Key, group.Sender,
                group.Subject, group.FolderDestinationLabel ?? group.DestinationLabel, group.Count, group.Excluded, group.Moved,
                group.Skipped, group.Failed, group.Unknown, group.MatchReason)
            {
                SourceFolderName = group.SourceFolderName,
                Unsubscribe = group.Unsubscribe is { } unsubscribe
                    ? new(unsubscribe.Status, unsubscribe.Domain, unsubscribe.Selected, unsubscribe.Outcome) : null
            }).ToArray(), plan.Source == CleanupPlanSource.Agent);
    }

    private sealed class InboxBriefingPaneInputs(IInboxBriefings briefings, IMailContentSource mail,
        ICleanupPlans plans, IInboxTriage triage, ITayOsUser user, ConnectedAccountSettings settings,
        IAgentOrchestratorService jobs) : IInboxBriefingInputs
    {
        public async Task<IReadOnlyList<PaneInboxMailbox>> MailboxesAsync(CancellationToken ct) =>
            ToPaneMailboxes(await briefings.MailboxesAsync(ct), settings);

        public Task<InboxBriefing?> ReadAsync(string alias, CancellationToken ct) =>
            briefings.ReadAsync(alias, ct);

        public Task<InboxDigestSummary?> ReadDigestAsync(string alias, CancellationToken ct) =>
            briefings.ReadDigestAsync(alias, ct);

        public Task<InboxBriefing?> ReadAutomaticPageAsync(string alias, int offset, int count, CancellationToken ct) =>
            briefings.ReadAutomaticPageAsync(alias, offset, count, ct);

        public Task<InboxTriageStatus?> TriageStatusAsync(string alias, CancellationToken ct) =>
            triage.StatusAsync(alias, ct);

        public async Task<bool> SetTriageConsentAsync(string alias, Guid disclosedGrant, bool enabled, CancellationToken ct)
        {
            if (!await triage.SetConsentAsync(alias, disclosedGrant, enabled, ct))
            {
                return false;
            }
            if (enabled)
            {
                // Queue the opt-in's full snapshot now rather than waiting for the next scheduled sync.
                try
                {
                    await jobs.QueueAsync(new TabWorkRequest($"inbox-triage-sync:{alias}:{Guid.NewGuid():N}", "mail",
                        "Inbox sync for automatic triage", Kind: MailJobKinds.SyncInbox, ConnectionAlias: alias), ct);
                }
                catch (InvalidOperationException)
                {
                    // The connection was removed meanwhile.
                }
            }
            return true;
        }

        public async Task<BriefingOriginal?> ReadOriginalAsync(string alias, BriefingMessage message, CancellationToken ct)
        {
            var cached = await mail.ReadMessageAsync(alias, message.Id, ct);
            if (cached?.Id != InboxContent.Id(alias, message.ContentVersion, message.Id))
            {
                return null;
            }
            var account = await user.ReadAccountAsync(alias, ct);
            return new(cached.Body, account?.MessageLink?.WebLink(message.Id));
        }

        public Task<bool> UpdateAsync(string alias, Guid revision, BriefingEdit edit, CancellationToken ct) =>
            briefings.UpdateAsync(alias, revision, briefing =>
            {
                var ids = edit.Ids.ToHashSet(StringComparer.Ordinal);
                var targets = briefing.Messages.Where(m => ids.Contains(m.Id)).ToArray();
                if (targets.Length == 0 || targets.Length != ids.Count || targets.Any(m => !CanEdit(m, edit)))
                {
                    return null;
                }
                return briefing with { Messages = briefing.Messages.Select(m => ids.Contains(m.Id) ? Edit(m, edit) : m).ToArray() };
            }, ct);

        private static bool CanEdit(BriefingMessage m, BriefingEdit edit) => edit.Kind switch
        {
            BriefingEditKind.Handled or BriefingEditKind.NotForMe => m.Section == BriefingSection.NeedsYou,
            BriefingEditKind.NeedsMe => m.Section == BriefingSection.Fyi,
            BriefingEditKind.Keep or BriefingEditKind.Include => !m.KeepLocked && m.Section is BriefingSection.Fyi or BriefingSection.Junk,
            BriefingEditKind.CompleteAction or BriefingEditKind.ReopenAction =>
                m.Section == BriefingSection.NeedsYou && edit.ActionIndex is int i && i >= 0 && i < m.Actions.Count,
            _ => false
        };

        private static BriefingMessage Edit(BriefingMessage m, BriefingEdit edit) => edit.Kind switch
        {
            BriefingEditKind.Handled => m with { Section = BriefingSection.Handled },
            BriefingEditKind.NotForMe => m with { Section = BriefingSection.Fyi, Keep = true, Why = "You marked this as not for you." },
            BriefingEditKind.NeedsMe => m with { Section = BriefingSection.NeedsYou, Why = "You marked this as needing you." },
            BriefingEditKind.Keep => m with { Keep = true },
            BriefingEditKind.Include => m with { Keep = false },
            BriefingEditKind.CompleteAction or BriefingEditKind.ReopenAction => m with
            {
                Actions = m.Actions.Select((a, i) => i == edit.ActionIndex
                    ? a with { Done = edit.Kind == BriefingEditKind.CompleteAction } : a).ToArray()
            },
            _ => throw new ArgumentOutOfRangeException(nameof(edit))
        };

        public async Task<PaneCleanupPlan?> ReadPlanAsync(string alias, Guid planId, CancellationToken ct) =>
            await plans.GetAsync(planId, ct) is { } plan && plan.MailboxAlias == alias && plan.Source == CleanupPlanSource.Briefing
                ? MailPaneCleanup.ToPanePlan(plan) : null;

        public async Task<PaneCleanupPlan?> SelectAsync(string alias, Guid planId, string key, bool selected, CancellationToken ct) =>
            MailPaneCleanup.ToPanePlan(await plans.SetBriefingGroupSelectedAsync(alias, planId, key, selected, ct));

        public async Task<PaneCleanupPlan?> SetUnsubscribeSelectedAsync(string alias, Guid planId, string key, bool selected,
            CancellationToken ct) =>
            await ReadPlanAsync(alias, planId, ct) is null ? null
                : MailPaneCleanup.ToPanePlan(await plans.SetUnsubscribeSelectedAsync(alias, planId, key, selected, ct));
    }
}
