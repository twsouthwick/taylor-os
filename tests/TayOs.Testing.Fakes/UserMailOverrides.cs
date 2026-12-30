using Microsoft.Extensions.DependencyInjection;
using TayOs.Mail;
using TayOs.Plugins;
using TayOs.Services;

namespace TayOs.Testing.Fakes;

/// <summary>
/// Test replacements for a user's Mail read APIs, by owner. A decorator link registered with <see cref="Register"/> applies
/// them after the Mail owner link adds the user's stores; with none registered, the user keeps the real ones.
/// </summary>
public sealed class UserMailOverrides
{
    public Func<Guid, IMailContentSource>? Content { get; init; }
    public Func<Guid, IMailClassificationStore>? Classifications { get; init; }
    public Func<Guid, IMessageThreadSource>? Threads { get; init; }
    public Func<Guid, IInboxBriefings>? Briefings { get; init; }

    public static ITayOsBuilder Register(ITayOsBuilder tayOs) => tayOs.AddFeatureProvider<IUserFeatureContext, Link>(order: 10);

    private sealed class Link : IFeatureProvider<IUserFeatureContext>
    {
        public ValueTask AddFeaturesAsync(IUserFeatureContext context, Func<ValueTask> next, CancellationToken ct)
        {
            var user = context.Host;
            if (context.Services.GetService<UserMailOverrides>() is { } overrides && user.Features.Get<IUserMail>() is { } mail)
                user.Features.Set<IUserMail>(new Mail(mail, overrides, user.Id));
            return next();
        }
    }

    private sealed class Mail(IUserMail inner, UserMailOverrides overrides, Guid owner) : IUserMail
    {
        public IMailInbox Inbox => inner.Inbox;
        public IMailContentSource Content => overrides.Content?.Invoke(owner) ?? inner.Content;
        public IMailClassificationStore Classifications => overrides.Classifications?.Invoke(owner) ?? inner.Classifications;
        public IMessageThreadSource Threads => overrides.Threads?.Invoke(owner) ?? inner.Threads;
        public IInboxBriefings Briefings => overrides.Briefings?.Invoke(owner) ?? inner.Briefings;
        public ISavedTodayInbox SavedToday => inner.SavedToday;
        public IInboxTriage Triage => inner.Triage;
        public IMailFolderSelection FolderSelection => inner.FolderSelection;
        public IMailFolderBrowsing Folders => inner.Folders;
        public ICleanupPlans CleanupPlans => inner.CleanupPlans;
        public ICleanupInstructions CleanupInstructions => inner.CleanupInstructions;
        public IMailboxOperationStore Operations => inner.Operations;
        public IMailboxSelectionStore Selection => inner.Selection;
        public IMessageSimilarity Similarity => inner.Similarity;
        public IMessageDigests Digests => inner.Digests;
    }
}
