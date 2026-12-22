using MimeKit;

namespace TayOs.Mail;

internal sealed class MailFolderBrowsing(MailFolderStore store, MailAccounts accounts, IHtmlToText html,
    ILogger<MailFolderBrowsing> logger) : IMailFolderBrowsing
{
    private const int MaxPathDepth = 32;
    private const int MaxMessageBytes = 2 * 1024 * 1024;

    public Task<IReadOnlyList<SavedMailFolder>> ListAsync(CancellationToken ct) => store.ListReadableAsync(ct);

    public async Task<IReadOnlyList<MailFolderPathItem>?> GetPathAsync(MailFolderKey folder, CancellationToken ct)
    {
        try
        {
            if ((await accounts.ResolveAsync(folder.Alias, ct))?.Folders is not { } feature)
            {
                return null;
            }
            List<MailFolderPathItem> path = [];
            HashSet<string> seen = new(StringComparer.Ordinal);
            string? id = folder.FolderId;
            while (id is not null && path.Count < MaxPathDepth && seen.Add(id))
            {
                if (await feature.GetAsync(id, ct) is not { } item || item.Id != id)
                {
                    break;
                }
                path.Add(new(item.Id, item.DisplayName));
                id = item.ParentId;
            }
            path.Reverse();
            return path.Count == 0 ? null : path;
        }
        catch (Exception exception) when (IsProviderReadFailure(exception, ct))
        {
            logger.LogWarning("Could not resolve the shape of a watched mail folder: {Failure}.", FailureName(exception));
            return null;
        }
    }

    public Task<SavedFolderPage> SearchAsync(MailFolderKey folder, string search, int offset, int count, CancellationToken ct) =>
        store.SearchAsync(folder, search, offset, count, ct);

    public Task<SavedFolderReading?> ReadPreviewAsync(MailFolderKey folder, string messageId, CancellationToken ct) =>
        store.ReadPreviewAsync(folder, messageId, ct);

    public async Task<SavedFolderReading?> ReadAsync(MailFolderKey folder, string messageId, CancellationToken ct)
    {
        if (await store.ReadPreviewAsync(folder, messageId, ct) is null)
        {
            return null;
        }

        var grant = await accounts.GetGrantAsync(folder.Alias, ct);
        if (grant is null || !grant.Access.HasFlag(ConnectedAccountAccess.MailRead))
        {
            return null;
        }
        try
        {
            if ((await accounts.ResolveAsync(folder.Alias, ct))?.RawMessages is not { } feature)
            {
                return await store.ReadPreviewAsync(folder, messageId, ct);
            }
            var raw = await feature.ReadAsync(messageId, MaxMessageBytes, async token =>
            {
                if (await accounts.GetGrantAsync(folder.Alias, token) != grant
                    || await store.ReadPreviewAsync(folder, messageId, token) is null)
                {
                    throw new AccountProviderException(AccountProviderFailure.ReconnectRequired);
                }
            }, ct);
            if (raw.Status != RawMessageStatus.Read)
            {
                return await store.ReadPreviewAsync(folder, messageId, ct);
            }
            using var stream = new MemoryStream(raw.Content.ToArray(), writable: false);
            var mime = await MimeMessage.LoadAsync(stream, ct);
            var text = mime.TextBody is { Length: > 0 } plain ? ConversationContent.CheckedText(plain)
                : mime.HtmlBody is { Length: > 0 } markup ? html.Convert(markup) : null;
            var current = await store.ReadPreviewAsync(folder, messageId, ct);
            return current is not null && !string.IsNullOrWhiteSpace(text) && await accounts.GetGrantAsync(folder.Alias, ct) == grant
                ? current with { Text = text, IsPreview = false } : current;
        }
        catch (Exception exception) when (IsProviderReadFailure(exception, ct))
        {
            logger.LogWarning("Could not load a watched folder message body: {Failure}.", FailureName(exception));
        }
        catch (FormatException)
        {
            logger.LogWarning("Could not parse a watched folder message body.");
        }
        return await store.ReadPreviewAsync(folder, messageId, ct);
    }

    private static bool IsProviderReadFailure(Exception exception, CancellationToken ct) =>
        exception is AccountProviderException or HttpRequestException or TimeoutException
        || exception is OperationCanceledException && !ct.IsCancellationRequested;

    private static string FailureName(Exception exception) =>
        exception is AccountProviderException provider ? provider.Failure.ToString() : exception.GetType().Name;
}
