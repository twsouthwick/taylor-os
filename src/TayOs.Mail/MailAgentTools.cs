namespace TayOs.Mail;

internal sealed class MailAgentScope(IInboxBriefings inbox, ITayOsUser user, IConnectedAccountRevisions accounts)
    : AgentToolScopeProvider<AgentAccountResource>
{
    public override string ToolLabel => "Mail";
    public override string ScopeLabel => "Connected mailbox account";
    public override string Missing => "Connect a mailbox or add read mail access in Accounts, then sync it in Mail.";

    public override async Task<IReadOnlyList<AgentToolScopeOption>> ListAsync(CancellationToken ct)
    {
        var choices = new List<AgentToolScopeOption>();
        foreach (var account in await user.Accounts.ListAsync(ct))
        {
            if (!account.Access.HasFlag(ConnectedAccountAccess.MailRead))
            {
                choices.Add(new(account.Alias, $"{account.DisplayName} (no read mail access)", Disabled: true));
            }
        }
        foreach (var mailbox in await inbox.MailboxesAsync(ct))
        {
            if (mailbox.LastSuccessAtUtc is not null && mailbox.Status != InboxSyncStatus.Reconnect
                && await accounts.ReadAsync<IInboxChangesFeature>(mailbox.Alias, ct) is not null)
            {
                choices.Add(new(mailbox.Alias, mailbox.DisplayName));
            }
        }
        return choices;
    }

    public override async Task<AgentToolResourceGrant<AgentAccountResource>?> ResolveAsync(Guid ownerId, string alias, CancellationToken ct) =>
        ownerId == user.Id && await accounts.ReadAsync<IInboxChangesFeature>(alias, ct) is { } revision
            ? new(new(alias), revision) : null;

    public override string Describe(AgentAccountResource resource) => $"Account: {resource.Alias}";
}

internal sealed class ReadAgentMail(IMailContentSource mail, ITayOsUser user)
    : IAgentToolHandler<AgentAccountResource, RecentItemsArguments, AgentExcerpts>
{
    public async Task<AgentExcerpts> ReadAsync(AgentToolContext<AgentAccountResource> context, RecentItemsArguments arguments,
        CancellationToken ct) => new([.. (await ReadItemsAsync(context.Resource, arguments, false, ct)).Select(item => item.Excerpt)]);

    internal async Task<AgentReadItem[]> ReadItemsAsync(AgentAccountResource resource, RecentItemsArguments arguments,
        bool includeLinks, CancellationToken ct)
    {
        var count = arguments.GetCount();
        var messages = await mail.ReadMessagesAsync(resource.Alias, count, ct);
        var account = includeLinks ? await user.Accounts.GetAsync(resource.Alias, ct) : null;
        var links = account?.Features.Get<IMessageLinkFeature>();
        return [.. messages.Take(count).Select(message => new AgentReadItem(
            AgentExcerpts.Item(message.Id, message.Subject, message.ReceivedAt, message.Body),
            message.ProviderMessageId is { } id ? links?.WebLink(id) : null))];
    }
}

internal static class MailAgentTools
{
    extension(ITayOsBuilder builder)
    {
        internal ITayOsBuilder AddMailAgentTools() =>
            builder.Builder.Services.Any(service => service.ServiceType == typeof(ReadAgentMail)) ? builder
            : builder.AddAgentToolScope<AgentAccountResource, MailAgentScope>()
                .AddAgentTool<ReadAgentMail, AgentAccountResource, RecentItemsArguments, AgentExcerpts>(
                    "tayos.mail", "Read recent synced Inbox excerpts from the selected mailbox. Limit 1-10, default 5.",
                    RecentItemsArguments.Valid, AgentExcerpts.Valid,
                    (reader, context, ct) => reader.ReadItemsAsync(context.Resource, new(), true, ct));
    }
}
