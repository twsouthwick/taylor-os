using System.Collections.Concurrent;
using System.Text.Json;

namespace TayOs.Services;

public enum MailboxOperationType
{
    Review,
    BatchMove,
    BatchDelete,
    FolderDelete
}

public sealed record PreparedMailboxOperation(
    string OperationId,
    MailboxOperationType Type,
    string MailboxAlias,
    string Folder,
    IReadOnlyList<string> MessageIds,
    string? DestinationFolderId,
    string? TargetFolderId,
    DateTimeOffset ExpiresAtUtc,
    string Summary);

/// <summary>
/// Stores prepared mailbox operations bound to a mailbox + expiry, mirroring the JS extension's
/// prepare/confirm/cancel safety model: nothing destructive ever runs until a caller explicitly
/// confirms the exact operation ID with dryRun = false, and confirmations are rejected once the
/// operation expires or if they target a different mailbox than the one it was prepared for.
/// </summary>
public sealed class MailboxOperationService
{
    private static readonly TimeSpan OperationLifetime = TimeSpan.FromMinutes(5);

    private readonly MailboxAuthService _authService;
    private readonly ConcurrentDictionary<string, PreparedMailboxOperation> _operations = new(StringComparer.OrdinalIgnoreCase);

    public MailboxOperationService(MailboxAuthService authService)
    {
        _authService = authService;
    }

    public string PrepareReview(string mailboxAlias, string folder, int messageCount, string action = "review")
    {
        var operation = Store(new PreparedMailboxOperation(
            NewOperationId(),
            MailboxOperationType.Review,
            NormalizeAlias(mailboxAlias),
            folder,
            Array.Empty<string>(),
            DestinationFolderId: null,
            TargetFolderId: null,
            DateTimeOffset.UtcNow.Add(OperationLifetime),
            $"Prepared a {action} for {Math.Max(0, messageCount)} message(s) in {folder}."));

        return Preview(operation);
    }

    public string PrepareBatchMove(string mailboxAlias, string folder, IReadOnlyList<string> messageIds, string destinationFolderId)
    {
        if (messageIds.Count == 0)
        {
            return JsonSerializer.Serialize(new { message = "At least one messageId is required." });
        }

        if (string.IsNullOrWhiteSpace(destinationFolderId))
        {
            return JsonSerializer.Serialize(new { message = "destinationFolderId is required." });
        }

        var operation = Store(new PreparedMailboxOperation(
            NewOperationId(),
            MailboxOperationType.BatchMove,
            NormalizeAlias(mailboxAlias),
            folder,
            messageIds,
            destinationFolderId,
            TargetFolderId: null,
            DateTimeOffset.UtcNow.Add(OperationLifetime),
            $"Prepared a move of {messageIds.Count} message(s) from {folder} to folder {destinationFolderId}."));

        return Preview(operation);
    }

    public string PrepareBatchDelete(string mailboxAlias, string folder, IReadOnlyList<string> messageIds)
    {
        if (messageIds.Count == 0)
        {
            return JsonSerializer.Serialize(new { message = "At least one messageId is required." });
        }

        var operation = Store(new PreparedMailboxOperation(
            NewOperationId(),
            MailboxOperationType.BatchDelete,
            NormalizeAlias(mailboxAlias),
            folder,
            messageIds,
            DestinationFolderId: null,
            TargetFolderId: null,
            DateTimeOffset.UtcNow.Add(OperationLifetime),
            $"Prepared a delete of {messageIds.Count} message(s) from {folder}."));

        return Preview(operation);
    }

    public string PrepareFolderDelete(string mailboxAlias, string folderId, string folderDisplayName)
    {
        if (string.IsNullOrWhiteSpace(folderId))
        {
            return JsonSerializer.Serialize(new { message = "folderId is required." });
        }

        var operation = Store(new PreparedMailboxOperation(
            NewOperationId(),
            MailboxOperationType.FolderDelete,
            NormalizeAlias(mailboxAlias),
            folderDisplayName,
            Array.Empty<string>(),
            DestinationFolderId: null,
            TargetFolderId: folderId,
            DateTimeOffset.UtcNow.Add(OperationLifetime),
            $"Prepared deletion of folder '{folderDisplayName}' ({folderId})."));

        return Preview(operation);
    }

    public async Task<string> ConfirmReviewAsync(string operationId, string? mailboxAlias, bool dryRun, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return JsonSerializer.Serialize(new { message = "operationId is required." });
        }

        if (!_operations.TryGetValue(operationId, out var operation))
        {
            return JsonSerializer.Serialize(new { operationId, status = "not-found", message = "No prepared operation matches that ID; it may have expired or already executed." });
        }

        if (operation.ExpiresAtUtc < DateTimeOffset.UtcNow)
        {
            _operations.TryRemove(operationId, out _);
            return JsonSerializer.Serialize(new { operationId, status = "expired", message = "The prepared operation expired after 5 minutes. Prepare it again." });
        }

        var confirmingAlias = string.IsNullOrWhiteSpace(mailboxAlias) ? operation.MailboxAlias : NormalizeAlias(mailboxAlias);
        if (!string.Equals(confirmingAlias, operation.MailboxAlias, StringComparison.OrdinalIgnoreCase))
        {
            return JsonSerializer.Serialize(new
            {
                operationId,
                status = "mailbox-mismatch",
                message = $"This operation is bound to mailbox '{operation.MailboxAlias}' and cannot be executed against '{confirmingAlias}'."
            });
        }

        if (dryRun)
        {
            return JsonSerializer.Serialize(new
            {
                operationId,
                mailboxAlias = operation.MailboxAlias,
                status = "confirmed-dry-run",
                dryRun = true,
                summary = operation.Summary,
                message = "Dry run confirmed: the operation is prepared and safe to execute only after explicit non-dry-run approval."
            });
        }

        // Executing consumes the prepared operation: it is single-use, matching the JS
        // extension's behavior where an executed (or canceled) operation cannot be replayed.
        _operations.TryRemove(operationId, out _);

        return operation.Type switch
        {
            MailboxOperationType.Review => JsonSerializer.Serialize(new { operationId, status = "confirmed", message = "Review acknowledged; no Graph write was required for a review-only operation." }),
            MailboxOperationType.BatchMove => await ExecuteBatchMoveAsync(operation, cancellationToken),
            MailboxOperationType.BatchDelete => await ExecuteBatchDeleteAsync(operation, cancellationToken),
            MailboxOperationType.FolderDelete => await ExecuteFolderDeleteAsync(operation, cancellationToken),
            _ => JsonSerializer.Serialize(new { operationId, status = "unsupported" })
        };
    }

    public string CancelOperation(string operationId)
    {
        if (_operations.TryRemove(operationId, out _))
        {
            return JsonSerializer.Serialize(new { operationId, status = "canceled" });
        }

        return JsonSerializer.Serialize(new { operationId, status = "not-found" });
    }

    private async Task<string> ExecuteBatchMoveAsync(PreparedMailboxOperation operation, CancellationToken cancellationToken)
    {
        var graphClient = _authService.CreateGraphClient(operation.MailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var results = new List<object>();
        foreach (var messageId in operation.MessageIds)
        {
            try
            {
                var moved = await graphClient.Me.Messages[messageId].Move.PostAsync(
                    new Microsoft.Graph.Me.Messages.Item.Move.MovePostRequestBody { DestinationId = operation.DestinationFolderId },
                    cancellationToken: cancellationToken);
                results.Add(new { messageId, status = "moved", newId = moved?.Id });
            }
            catch (Exception ex)
            {
                // Graph did not return a definitive success; report the item as failed rather
                // than assuming success or silently retrying an ambiguous write.
                results.Add(new { messageId, status = "failed", error = ex.Message });
            }
        }

        return JsonSerializer.Serialize(new
        {
            operationId = operation.OperationId,
            mailboxAlias = operation.MailboxAlias,
            status = "executed",
            action = "move",
            results
        });
    }

    private async Task<string> ExecuteBatchDeleteAsync(PreparedMailboxOperation operation, CancellationToken cancellationToken)
    {
        var graphClient = _authService.CreateGraphClient(operation.MailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        var results = new List<object>();
        foreach (var messageId in operation.MessageIds)
        {
            try
            {
                await graphClient.Me.Messages[messageId].DeleteAsync(cancellationToken: cancellationToken);
                results.Add(new { messageId, status = "deleted" });
            }
            catch (Exception ex)
            {
                results.Add(new { messageId, status = "failed", error = ex.Message });
            }
        }

        return JsonSerializer.Serialize(new
        {
            operationId = operation.OperationId,
            mailboxAlias = operation.MailboxAlias,
            status = "executed",
            action = "delete",
            results
        });
    }

    private async Task<string> ExecuteFolderDeleteAsync(PreparedMailboxOperation operation, CancellationToken cancellationToken)
    {
        var graphClient = _authService.CreateGraphClient(operation.MailboxAlias, out var errorResult);
        if (graphClient is null)
        {
            return errorResult;
        }

        try
        {
            await graphClient.Me.MailFolders[operation.TargetFolderId].DeleteAsync(cancellationToken: cancellationToken);
            return JsonSerializer.Serialize(new
            {
                operationId = operation.OperationId,
                mailboxAlias = operation.MailboxAlias,
                status = "executed",
                action = "delete-folder",
                folderId = operation.TargetFolderId
            });
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new
            {
                operationId = operation.OperationId,
                mailboxAlias = operation.MailboxAlias,
                status = "failed",
                action = "delete-folder",
                folderId = operation.TargetFolderId,
                error = ex.Message
            });
        }
    }

    private PreparedMailboxOperation Store(PreparedMailboxOperation operation)
    {
        _operations[operation.OperationId] = operation;
        return operation;
    }

    private static string Preview(PreparedMailboxOperation operation)
    {
        return JsonSerializer.Serialize(new
        {
            operationId = operation.OperationId,
            type = operation.Type.ToString(),
            mailboxAlias = operation.MailboxAlias,
            folder = operation.Folder,
            messageCount = operation.MessageIds.Count,
            expiresAtUtc = operation.ExpiresAtUtc,
            summary = operation.Summary,
            status = "prepared"
        });
    }

    private static string NewOperationId() => $"mail-{Guid.NewGuid():N}";

    private static string NormalizeAlias(string? alias) => string.IsNullOrWhiteSpace(alias) ? "workiq" : alias;
}
