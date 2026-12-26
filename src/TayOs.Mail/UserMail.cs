namespace TayOs.Mail;

/// <summary>
/// The Mail module's owner link: puts the user's Mail stores on the user, bound to that user. Read the read APIs with
/// <c>user.Mail</c>, which decorator links can wrap, and the module's own stores with <see cref="UserMail.Of"/>.
/// </summary>
internal sealed class MailUserLink : IFeatureProvider<IUserFeatureContext>
{
    public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
    {
        var user = context.Host;
        var services = context.Services;
        var mail = new UserMail(user, services);
        user.Features.Set(mail);
        user.Features.Set<IUserMail>(mail);
        user.SetAgentToolScope<AgentAccountResource>(() => ActivatorUtilities.CreateInstance<MailAgentScope>(services, user));
        return next();
    }
}

/// <summary>Creates each of the user's Mail stores the first time it's read, from the services the user was opened with.</summary>
internal sealed class UserMail(ITayOsUser user, IServiceProvider services) : IUserMail
{
    internal ITayOsUser User => user;

    internal MailAccounts Accounts => field ??= Create<MailAccounts>(user);
    internal InboxStore InboxStore => field ??= Create<InboxStore>(user);
    internal InboxMessageThreadSource ThreadSource => field ??= Create<InboxMessageThreadSource>(InboxStore, user);
    internal MailFolderStore FolderStore => field ??= Create<MailFolderStore>(user);
    internal MessageBodyStore Bodies => field ??= Create<MessageBodyStore>(user);
    internal SentMailStore Sent => field ??= Create<SentMailStore>(user);
    internal SentMailSync SentSync => field ??= Create<SentMailSync>(Sent, Bodies);
    internal MailFolderSync FolderSync => field ??= Create<MailFolderSync>(FolderStore);
    internal InboxBriefingStore BriefingStore => field ??= Create<InboxBriefingStore>(user);
    internal InboxTriageStore TriageStore => field ??= Create<InboxTriageStore>(user);
    internal CleanupPlanStore CleanupPlanStore => field ??= Create<CleanupPlanStore>(user);
    internal CleanupInstructionStore CleanupInstructionStore => field ??= Create<CleanupInstructionStore>(user);
    internal CleanupAgentStore CleanupAgent => field ??= Create<CleanupAgentStore>(user);
    internal CleanupUnsubscribeChecks UnsubscribeChecks => field ??= Create<CleanupUnsubscribeChecks>(Accounts, CleanupPlanStore);
    internal MessageDigestStore DigestStore => field ??= Create<MessageDigestStore>(user);
    internal MessageEmbeddingStore EmbeddingStore => field ??= Create<MessageEmbeddingStore>(user);

    public IMailInbox Inbox => InboxStore;
    public IMailContentSource Content => InboxStore;
    public IMailClassificationStore Classifications => InboxStore;
    public IMessageThreadSource Threads => ThreadSource;
    public IInboxBriefings Briefings => BriefingStore;
    public ISavedTodayInbox SavedToday => field ??= new SavedTodayInbox(InboxStore, BriefingStore);
    public IInboxTriage Triage => TriageStore;
    public IMailFolderSelection FolderSelection => field ??= Create<MailFolderSelection>(Accounts, FolderStore);
    public IMailFolderBrowsing Folders => field ??= Create<MailFolderBrowsing>(FolderStore, Accounts);
    public ICleanupPlans CleanupPlans => CleanupPlanStore;
    public ICleanupInstructions CleanupInstructions => CleanupInstructionStore;
    public IMailboxOperationStore Operations => field ??= Create<MailboxOperationService>(user);
    public IMailboxSelectionStore Selection => field ??= Create<MailboxSelectionStore>(user);
    public IMessageSimilarity Similarity => field ??= Create<MessageSimilarity>(EmbeddingStore);
    public IMessageDigests Digests => DigestStore;

    internal static UserMail Of(ITayOsUser user) => user.Features.Get<UserMail>()
        ?? throw new InvalidOperationException("The user's Mail stores weren't added by the Mail module.");

    private T Create<T>(params object[] arguments) => ActivatorUtilities.CreateInstance<T>(services, arguments);

    private sealed class SavedTodayInbox(InboxStore inbox, InboxBriefingStore briefings) : ISavedTodayInbox
    {
        public Task<InboxToday> ReadNeedsYouAsync(CancellationToken ct) => inbox.ReadForPaperAsync(ct);
        public Task<InboxBriefing?> ReadBriefingAsync(string alias, CancellationToken ct) => briefings.ReadAsync(alias, ct);
    }
}

internal static class MailUserRegistration
{
    extension(ITayOsBuilder builder)
    {
        /// <summary>
        /// Adds the Mail owner link to the user chain, with shared registrations that forward to the scope's user for host
        /// pane inputs that still take Mail's read APIs from DI.
        /// </summary>
        internal ITayOsBuilder AddMailUser()
        {
            var services = builder.Builder.Services;
            Forward(services, mail => mail.Inbox);
            Forward(services, mail => mail.Content);
            Forward(services, mail => mail.Classifications);
            Forward(services, mail => mail.Threads);
            Forward(services, mail => mail.Briefings);
            Forward(services, mail => mail.SavedToday);
            Forward(services, mail => mail.Triage);
            Forward(services, mail => mail.FolderSelection);
            Forward(services, mail => mail.Folders);
            Forward(services, mail => mail.CleanupPlans);
            Forward(services, mail => mail.CleanupInstructions);
            Forward(services, mail => mail.Operations);
            Forward(services, mail => mail.Selection);
            Forward(services, mail => mail.Similarity);
            Forward(services, mail => mail.Digests);
            return builder.AddFeatureProvider<IUserFeatureContext, MailUserLink>();
        }
    }

    private static void Forward<T>(IServiceCollection services, Func<IUserMail, T> read) where T : class =>
        services.TryAddScoped(provider => read(provider.GetRequiredService<ITayOsUser>().Mail));
}
