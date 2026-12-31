using System.Globalization;
using System.Text.Json;
using TayOs.Papers;
using TayOs.Today;
using static TayOs.Today.PaperSourceState;

namespace TayOs.Mail;

internal sealed class MailPaperContributor(ITransientFailureDetector transient, ILogger<MailPaperContributor> logger)
    : ITodayPaperContributor
{
    private const int MaxStories = 6;

    private ITayOsUser? _user;

    public PaperSectionDescriptor Section => new("mail", "Inbox", 20, PaperSectionPresentation.Correspondence,
        Display: new("Needs you", "From your Inbox", "Needs you", "No saved Needs you items.",
            "Copilot didn't choose any Inbox items for this edition.", "mail", "Open Mail")
        {
            UnavailableStoryLinkLabel = "Open in Mail",
            UnavailableStoryPrintNote = "Read it in Mail.",
            PrintStorySingular = "Needs you item",
            PrintStoryPlural = "Needs you items",
        });

    public string EditorialInstructions =>
        "Set fullText to true only for a mail candidate whose exact wording or context matters, at most 2; "
        + "for other mail the saved summary or subject is enough.";

    public int? LeadRank(PaperStory story, PaperReadContext context) =>
        ((PaperCorrespondence)story).SavedSummary is not null ? 0 : 1;

    public IEnumerable<PaperCandidate> Candidates(PaperSection<PaperStory> section, PaperReadContext context) =>
        section.Items.Cast<PaperCorrespondence>().Select((item, i) => new PaperCandidate($"m{i + 1}", item,
            JsonSerializer.SerializeToElement(new
            {
                kind = "mail",
                sender = AiJobReplies.Clean(item.Facts.Sender, 120),
                subject = AiJobReplies.Clean(item.Facts.Subject, 200),
                received = TimeZoneInfo.ConvertTime(item.Facts.ReceivedAt, context.Zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                savedSummary = item.SavedSummary is { } summary ? AiJobReplies.Clean(summary, 600) : null
            }), CanEnrich: true));

    public async Task<bool> HasAccessAsync(IReadOnlyList<PaperStory> stories, CancellationToken ct)
    {
        var aliases = stories.Cast<PaperCorrespondence>().Select(item => item.Facts.MailboxAlias).ToHashSet(StringComparer.Ordinal);
        var user = _user ?? throw new InvalidOperationException("Read the Mail section before checking its access.");
        var inbox = await user.Mail.SavedToday.ReadNeedsYouAsync(ct);
        return aliases.IsSubsetOf(inbox.Mailboxes.Where(mailbox => mailbox.CanReadMail).Select(mailbox => mailbox.Alias));
    }

    public async Task<PaperStory> EnrichAsync(ITayOsUser owner, PaperStory story, CancellationToken ct)
    {
        var message = (PaperCorrespondence)story;
        return message with { FullText = await LoadFullTextAsync(owner, message.Facts, ct) };
    }

    public async Task<PaperSection<PaperStory>> ReadAsync(PaperReadContext context, CancellationToken ct)
    {
        var now = context.Now;
        var user = _user = context.User ?? throw new InvalidOperationException("Reading Mail for the paper requires its user.");
        var saved = user.Mail.SavedToday;

        var inbox = await saved.ReadNeedsYouAsync(ct);
        var notes = new List<PaperSourceNotice>();
        if (inbox.Mailboxes.Count == 0)
            notes.Add(new(Missing, "No mailboxes are connected."));
        foreach (var mailbox in inbox.Mailboxes)
        {
            if (!mailbox.CanReadMail)
                notes.Add(new(Missing, $"Mail access is missing for {mailbox.DisplayName}."));
            else if (mailbox.Status is InboxSyncStatus.Failed or InboxSyncStatus.Reconnect or InboxSyncStatus.Cancelled)
                notes.Add(new(Failed, $"The latest Inbox sync for {mailbox.DisplayName} did not complete."));
            else if (mailbox.LastSuccessAtUtc is null)
                notes.Add(new(Missing, $"There is no saved Inbox sync for {mailbox.DisplayName}."));
            else if (now - mailbox.LastSuccessAtUtc >= TimeSpan.FromHours(1))
                notes.Add(new(Stale, $"The saved Inbox for {mailbox.DisplayName} may be out of date."));
        }

        var mailboxes = inbox.Mailboxes.Where(mailbox => mailbox.CanReadMail).ToDictionary(mailbox => mailbox.Alias, StringComparer.Ordinal);
        var messages = inbox.NeedsYou.Messages.Where(message => mailboxes.ContainsKey(message.MailboxAlias))
            .Take(MaxStories).ToArray();
        var byMailbox = new Dictionary<string, (IMessageLinkFeature? Link, Dictionary<(string, int), BriefingMessage> Summaries)>(StringComparer.Ordinal);
        foreach (var alias in messages.Select(message => message.MailboxAlias).Distinct(StringComparer.Ordinal))
        {
            IMessageLinkFeature? link = null;
            try
            {
                link = (await user.ReadAccountAsync(alias, ct))?.MessageLink;
            }
            catch (Exception ex) when (PaperReadFailures.IsUnavailable(transient, ex))
            {
                LogUnavailable("original email links", ex);
                notes.Add(new(Failed, $"Original links for {mailboxes[alias].DisplayName} could not be loaded."));
            }
            Dictionary<(string, int), BriefingMessage> summaries = [];
            try
            {
                if (await saved.ReadBriefingAsync(alias, ct) is { } briefing)
                {
                    var selected = messages.Where(message => message.MailboxAlias == alias)
                        .Select(message => (message.MessageId, message.ContentVersion)).ToHashSet();
                    var entries = briefing.Messages.Where(message => message.Section == BriefingSection.NeedsYou
                        && selected.Contains((message.Id, message.ContentVersion))).ToArray();
                    if (entries.Any(message => message.Stale))
                        notes.Add(new(Stale, $"Some saved briefing summaries for {mailboxes[alias].DisplayName} are out of date and not shown."));
                    summaries = entries.Where(message => !message.Stale && !string.IsNullOrWhiteSpace(message.Summary))
                        .ToDictionary(message => (message.Id, message.ContentVersion));
                }
            }
            catch (Exception ex) when (PaperReadFailures.IsUnavailable(transient, ex))
            {
                LogUnavailable("Inbox briefing", ex);
                notes.Add(new(Failed, $"The saved briefing for {mailboxes[alias].DisplayName} could not be read."));
            }
            byMailbox.Add(alias, (link, summaries));
        }
        return new(messages.Select(message =>
        {
            var (link, summaries) = byMailbox[message.MailboxAlias];
            var facts = new PaperCorrespondenceFacts(message.MailboxAlias, mailboxes[message.MailboxAlias].DisplayName,
                message.MessageId, message.ContentVersion, message.Sender, message.Subject, message.ReceivedAtUtc, link?.WebLink(message.MessageId));
            return (PaperStory)new PaperCorrespondence(facts, summaries.GetValueOrDefault((message.MessageId, message.ContentVersion))?.Summary)
            {
                SourceAccount = message.MailboxAlias
            };
        }).ToArray(), notes);
    }

    /// <summary>
    /// Reads one nominated message in full, after confirming it is still the same version in the owner's readable Needs
    /// you list. Only the message's text body is kept: no attachments, markup or remote content.
    /// </summary>
    private async Task<PaperFullText> LoadFullTextAsync(ITayOsUser user, PaperCorrespondenceFacts facts, CancellationToken ct)
    {
        try
        {
            await AuthorizeAsync(ct);
            var account = await user.ReadAccountAsync(facts.MailboxAlias, ct);
            if (account?.MessageBodies is not { } bodies)
                return Unavailable("The full message isn't available from this mailbox.");

            var message = await bodies.ReadBodyAsync(facts.MessageId, AuthorizeAsync, ct);
            var body = message.Id == facts.MessageId ? message.Body : null;
            await AuthorizeAsync(ct);
            return string.IsNullOrWhiteSpace(body)
                ? Unavailable("The message has no text to show.")
                : new(PaperFullTextState.Loaded, body.Trim('\r', '\n'));
        }
        catch (FullTextChangedException)
        {
            return Unavailable("The message changed or left Needs you after the edition was prepared.");
        }
        catch (AccountProviderException ex) when (ex.Failure == AccountProviderFailure.ReconnectRequired)
        {
            return Unavailable("Reconnect this mailbox in Accounts to load the full message.");
        }
        catch (Exception ex) when (ex is AccountProviderException or HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return Unavailable("The mail provider couldn't return the full message.");
        }

        async Task AuthorizeAsync(CancellationToken token)
        {
            var inbox = await user.Mail.SavedToday.ReadNeedsYouAsync(token);
            if (!inbox.Mailboxes.Any(mailbox => mailbox.Alias == facts.MailboxAlias && mailbox.CanReadMail)
                || !inbox.NeedsYou.Messages.Any(message => message.MailboxAlias == facts.MailboxAlias
                    && message.MessageId == facts.MessageId && message.ContentVersion == facts.ContentVersion))
                throw new FullTextChangedException();
        }
    }

    private static PaperFullText Unavailable(string reason) => new(PaperFullTextState.Unavailable, reason);

    private sealed class FullTextChangedException : Exception;

    private void LogUnavailable(string source, Exception ex) =>
        logger.LogWarning("The Today Paper could not read {Source} ({FailureType}).", source, ex.GetType().Name);
}
