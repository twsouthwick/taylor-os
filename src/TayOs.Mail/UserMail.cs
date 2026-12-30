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
    internal IInboxStore InboxSyncStore => field ??= ResolveStore<IInboxStore>();
    internal InboxMessageThreadSource ThreadSource => field ??= Create<InboxMessageThreadSource>(InboxStore, user);
    internal MailFolderStore FolderStore => field ??= Create<MailFolderStore>(user);
    private IMailFolderStore FolderSyncStore => field ??= ResolveStore<IMailFolderStore>();
    internal MessageBodyStore Bodies => field ??= Create<MessageBodyStore>(user);
    internal IMessageBodyStore BodyStore => field ??= ResolveStore<IMessageBodyStore>();
    internal SentMailSync SentSync => field ??= Create<SentMailSync>(FolderSyncStore, BodyStore);
    internal MailFolderSync FolderSync => field ??= Create<MailFolderSync>(FolderSyncStore);
    internal InboxBriefingStore BriefingStore => field ??= Create<InboxBriefingStore>(user);
    internal IInboxBriefingSource BriefingSource => field ??= ResolveStore<IInboxBriefingSource>();
    internal InboxTriageStore TriageStore => field ??= Create<InboxTriageStore>(user);
    internal IInboxTriageRunStore TriageRunStore => field ??= ResolveStore<IInboxTriageRunStore>();
    internal CleanupPlanStore CleanupPlanStore => field ??= Create<CleanupPlanStore>(user);
    internal CleanupInstructionStore CleanupInstructionStore => field ??= Create<CleanupInstructionStore>(user);
    internal CleanupAgentStore CleanupAgentStore => field ??= Create<CleanupAgentStore>(user);
    internal ICleanupPlanRuns CleanupRuns => field ??= ResolveStore<ICleanupPlanRuns>();
    internal ICleanupAgentMail CleanupAgent => field ??= ResolveStore<ICleanupAgentMail>();
    internal CleanupUnsubscribeChecks UnsubscribeChecks => field ??= Create<CleanupUnsubscribeChecks>(Accounts, CleanupRuns);
    internal MessageDigestStore DigestRecords => field ??= Create<MessageDigestStore>(user);
    internal IMessageDigestStore DigestStore => field ??= ResolveStore<IMessageDigestStore>();
    internal MessageEmbeddingStore EmbeddingStore => field ??= Create<MessageEmbeddingStore>(user);
    internal IMessageEmbeddingStore EmbeddingRuns => field ??= ResolveStore<IMessageEmbeddingStore>();

    public IMailInbox Inbox => InboxStore;
    public IMailContentSource Content => InboxStore;
    public IMailClassificationStore Classifications => InboxStore;
    public IMessageThreadSource Threads => ThreadSource;
    public IInboxBriefings Briefings => BriefingStore;
    public ISavedTodayInbox SavedToday => field ??= new SavedTodayInbox(InboxStore, BriefingStore);
    public IInboxTriage Triage => TriageStore;
    public IMailFolderSelection FolderSelection => field ??= Create<MailFolderSelection>(Accounts, FolderSyncStore);
    public IMailFolderBrowsing Folders => field ??= Create<MailFolderBrowsing>(FolderStore, Accounts);
    public ICleanupPlans CleanupPlans => field ??= ResolveStore<ICleanupPlans>();
    public ICleanupInstructions CleanupInstructions => field ??= ResolveStore<ICleanupInstructions>();
    public IMailboxOperationStore Operations => field ??= Create<MailboxOperationService>(user);
    public IMailboxSelectionStore Selection => field ??= Create<MailboxSelectionStore>(user);
    public IMessageSimilarity Similarity => field ??= Create<MessageSimilarity>(EmbeddingStore);
    public IMessageDigests Digests => DigestStore;

    internal static UserMail Of(ITayOsUser user) => user.Features.Get<UserMail>()
        ?? throw new InvalidOperationException("The user's Mail stores weren't added by the Mail module.");

    private T Create<T>(params object[] arguments) => ActivatorUtilities.CreateInstance<T>(services, arguments);

    // An override can supply a test store; the default receives the opened owner explicitly, never from DI.
    private T ResolveStore<T>() where T : class =>
        services.GetService<T>() ?? services.GetRequiredService<Func<ITayOsUser, T>>()(user);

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
        /// <summary>Adds the Mail owner link to the user chain.</summary>
        internal ITayOsBuilder AddMailUser()
        {
            var services = builder.Builder.Services;
            services.TryAddSingleton<Func<ITayOsUser, IInboxStore>>(_ => user => UserMail.Of(user).InboxStore);
            services.TryAddSingleton<Func<ITayOsUser, IMailFolderStore>>(_ => user => UserMail.Of(user).FolderStore);
            services.TryAddSingleton<Func<ITayOsUser, IInboxBriefingSource>>(_ => user => UserMail.Of(user).BriefingStore);
            services.TryAddSingleton<Func<ITayOsUser, IInboxTriageRunStore>>(_ => user => UserMail.Of(user).TriageStore);
            services.TryAddSingleton<Func<ITayOsUser, ICleanupPlans>>(_ => user => UserMail.Of(user).CleanupPlanStore);
            services.TryAddSingleton<Func<ITayOsUser, ICleanupPlanRuns>>(_ => user => UserMail.Of(user).CleanupPlanStore);
            services.TryAddSingleton<Func<ITayOsUser, ICleanupInstructions>>(_ => user => UserMail.Of(user).CleanupInstructionStore);
            services.TryAddSingleton<Func<ITayOsUser, ICleanupAgentMail>>(_ => user => UserMail.Of(user).CleanupAgentStore);
            services.TryAddSingleton<Func<ITayOsUser, IMessageDigestStore>>(_ => user => UserMail.Of(user).DigestRecords);
            services.TryAddSingleton<Func<ITayOsUser, IMessageEmbeddingStore>>(_ => user => UserMail.Of(user).EmbeddingStore);
            services.TryAddSingleton<Func<ITayOsUser, IMessageBodyStore>>(_ => user => UserMail.Of(user).Bodies);
            return builder.AddFeatureProvider<IUserFeatureContext, MailUserLink>();
        }
    }
}
