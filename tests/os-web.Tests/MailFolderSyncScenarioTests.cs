using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using TayOs.Mail;
using TayOs.Data;
using TayOs.Services;
using TayOs.Tests.Infrastructure;
using Xunit;
using static TayOs.Tests.Infrastructure.InboxDatabaseTest;

namespace TayOs.Tests;

/// <summary>
/// Folder sync beyond the Inbox through <c>AddMail()</c>: the per-account selection, each folder's own cursor and paging, moves
/// between watched folders, unwatching, and failures recorded on one folder. Synthetic folders only; nothing is written to a
/// provider.
/// </summary>
[Collection(AppHostCollection.Name)]
public sealed class MailFolderSyncScenarioTests(PostgresFixture postgres)
{
    [PostgresFact]
    public async Task BrowsingUsesTheOwnerFolderAndLiteralSearchAndReadsOnlyItsMessages()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        var raw = new FakeFolderBody();
        test.Provider.Folders = _ => folders;
        test.Provider.RawMessages = _ => raw;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.Mail.FolderSelection;
        var watchedReceipts = await selection.SetWatchedAsync(alias, "receipts", true, default);
        var watchedArchive = await selection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("receipts", Message("r1", "50%_ off"), Message("r2", "50XY off", isRead: true), Message("r3", "Receipt"));
        folders.Add("archive", Message("a1", "50%_ off"));
        await test.SyncAsync(test.OwnerId, alias);
        var browsing = test.Alice.Mail.Folders;
        var other = test.Bob.Mail.Folders;
        var key = new MailFolderKey(alias, "receipts");
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();

        // Act
        var list = await browsing.ListAsync(default);
        var path = await browsing.GetPathAsync(key, default);
        var pathFailures = new List<IReadOnlyList<MailFolderPathItem>?>();
        foreach (var failure in new Exception[] { new HttpRequestException(), new TaskCanceledException() })
        {
            folders.LookupFailure = failure;
            pathFailures.Add(await browsing.GetPathAsync(key, default));
        }
        folders.LookupFailure = null;
        var page = await browsing.SearchAsync(key, " OFF ", 1, 1, default);
        var literal = await browsing.SearchAsync(key, "%_", 0, 10, default);
        var bySender = await browsing.SearchAsync(key, "r2@example.test", 0, 10, default);
        var otherFolder = await browsing.ReadAsync(key, "a1", default);
        var bobList = await other.ListAsync(default);
        var bobSearch = await other.SearchAsync(key, "", 0, 10, default);
        var bobRead = await other.ReadAsync(key, "r1", default);
        var readsBeforeOpening = raw.Reads;
        var reading = await browsing.ReadAsync(key, "r1", default);
        var readsAfterOpening = raw.Reads;
        raw.Result = RawMessage.TooLarge;
        var preview = await browsing.ReadAsync(key, "r1", default);
        var failedReads = new List<SavedFolderReading?>();
        foreach (var failure in new Exception[] { new HttpRequestException(), new TaskCanceledException() })
        {
            raw.Failure = failure;
            failedReads.Add(await browsing.ReadAsync(key, "r1", default));
        }
        var cancelledPath = await Record.ExceptionAsync(() => browsing.GetPathAsync(key, canceled.Token));
        var unwatchResult = await selection.SetWatchedAsync(alias, "receipts", false, default);
        var unwatched = await browsing.ReadPreviewAsync(key, "r1", default);

        // Assert
        Assert.Equal((MailFolderWatchResult.Saved, MailFolderWatchResult.Saved), (watchedReceipts, watchedArchive));
        Assert.Equal([("archive", 1), ("receipts", 2)], list.Select(f => (f.Key.FolderId, f.UnreadCount)));
        Assert.Equal(["Archive", "Receipts"], path!.Select(f => f.Name));
        Assert.All(pathFailures, Assert.Null);
        Assert.Equal(2, page.Total);
        Assert.Equal("r2", Assert.Single(page.Messages).Id);
        Assert.Equal("r1", Assert.Single(literal.Messages).Id);
        Assert.Equal("r2", Assert.Single(bySender.Messages).Id);
        Assert.Null(otherFolder);
        Assert.Empty(bobList);
        Assert.Empty(bobSearch.Messages);
        Assert.Null(bobRead);
        Assert.Equal((0, 1), (readsBeforeOpening, readsAfterOpening));
        var opened = Assert.IsType<SavedFolderReading>(reading);
        Assert.False(opened.IsPreview);
        Assert.Equal("Your receipt is ready.", opened.Text?.Trim());
        Assert.False(opened.Message.IsRead);
        var tooLarge = Assert.IsType<SavedFolderReading>(preview);
        Assert.True(tooLarge.IsPreview);
        Assert.Equal("Preview of 50%_ off", tooLarge.Text);
        Assert.All(failedReads, read => Assert.Equal(tooLarge, read));
        Assert.IsAssignableFrom<OperationCanceledException>(cancelledPath);
        Assert.Equal(MailFolderWatchResult.Saved, unwatchResult);
        Assert.Null(unwatched);
    }

    private sealed class FakeFolderBody : IRawMessageFeature
    {
        public int Reads { get; private set; }
        public Exception? Failure { get; set; }
        public RawMessage Result { get; set; } = RawMessage.Read("""
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p>Your receipt is ready.</p><script>hidden text</script><img src="https://example.test/tracker">
            """u8.ToArray());

        public async Task<RawMessage> ReadAsync(string messageId, int maxBytes, ProviderRequestCheck authorize, CancellationToken ct)
        {
            await authorize(ct);
            Reads++;
            if (Failure is not null)
            {
                throw Failure;
            }
            return Result;
        }
    }

    [PostgresFact]
    public async Task InboxAndFolderDeltasLeaveUnmentionedSavedMessagesUnreadAndUnchanged()
    {
        // Arrange
        var reads = new MailMessageReads();
        await using var test = await CreateAsync(postgres, services => services.AddSingleton<IInterceptor>(reads));
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.Mail.FolderSelection;
        var watchResult = await selection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("archive", Message("folder-keep", "Keep in archive"), Message("folder-update", "Old folder subject"));
        await test.SeedAsync(test.OwnerId, alias, Message("inbox-keep", "Keep in Inbox"), Message("inbox-update", "Old Inbox subject"));

        await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId);
        async Task<(string Inbox, string Folder)> SavedRowsAsync() => (
            await Column(db, $"""SELECT to_jsonb(m)::text AS "Value" FROM mail.inbox_messages m WHERE "ProviderMessageId" = 'inbox-keep'"""),
            await Column(db, $"""SELECT to_jsonb(m)::text AS "Value" FROM mail.folder_messages m WHERE "ProviderMessageId" = 'folder-keep'"""));
        var before = await SavedRowsAsync();
        reads.Ids.Clear();
        test.Provider.Deliver(mailbox, Message("inbox-update", "New Inbox subject"));
        folders.Add("archive", Message("folder-update", "New folder subject"));

        // Act
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.Equal(MailFolderWatchResult.Saved, watchResult);
        Assert.Equal(["folder-update", "inbox-update"], reads.Ids.Order(StringComparer.Ordinal));
        Assert.Equal(before, await SavedRowsAsync());
    }

    private sealed class MailMessageReads : IMaterializationInterceptor
    {
        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);

        public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
        {
            if (materializationData.EntityType.GetTableName() is "inbox_messages" or "folder_messages")
            {
                Ids.Add(materializationData.GetPropertyValue<string>("ProviderMessageId"));
            }
            return entity;
        }
    }

    [PostgresTheory]
    [InlineData("inbox-with-overlap")]
    [InlineData("inbox-without-overlap")]
    [InlineData("watched-handoff")]
    [InlineData("global-removal")]
    public async Task AFolderDeltaReconcilesAllSavedMembershipsAndPreservesHandledStateOnMoves(string change)
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.Mail.FolderSelection;
        var fromInbox = change.StartsWith("inbox-", StringComparison.Ordinal);
        var archiveWatch = fromInbox
            ? MailFolderWatchResult.Saved
            : await selection.SetWatchedAsync(alias, "archive", true, default);
        var receiptsWatch = await selection.SetWatchedAsync(alias, "receipts", true, default);
        var message = Message("m1", "Labelled receipt");
        if (change is "inbox-with-overlap" or "global-removal")
            folders.Add("receipts", message);
        if (fromInbox)
        {
            folders.Add("INBOX", message);
            test.Provider.Deliver(mailbox, message);
        }
        else
            folders.Add("archive", message);
        await test.SyncAsync(test.OwnerId, alias);
        var handled = await test.Inbox.SetHandledAsync(alias, message.Id, true, default);
        var beforeMessages = (await test.Inbox.GetOverviewAsync(new(), default)).Messages;
        if (fromInbox)
        {
            folders.Remove("INBOX", message.Id);
            if (change == "inbox-without-overlap")
                folders.Add("receipts", message);
            test.Provider.RemoveFromInbox(mailbox, message.Id);
        }
        else if (change == "global-removal")
            folders.ExcludeFromSync("archive", message.Id);
        else
            folders.Move("archive", "receipts", message.Id);

        // Act
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        var overview = await test.Inbox.GetOverviewAsync(new(), default);
        await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId);
        var memberships = await db.Database.SqlQuery<string>(
            $"""SELECT "FolderId" AS "Value" FROM mail.folder_messages WHERE "ProviderMessageId" = {message.Id}""").ToListAsync();
        Assert.Equal((MailFolderWatchResult.Saved, MailFolderWatchResult.Saved, true), (archiveWatch, receiptsWatch, handled));
        var before = Assert.Single(beforeMessages);
        if (change == "global-removal")
        {
            Assert.Empty(memberships);
            Assert.Empty(overview.Messages);
            return;
        }
        Assert.Equal("receipts", Assert.Single(memberships));
        var watched = Assert.Single(overview.Messages);
        Assert.Equal((before.MessageId, "Receipts"), (watched.MessageId, watched.FolderName));
        Assert.NotNull(before.HandledAtUtc);
        Assert.Equal(before.HandledAtUtc, watched.HandledAtUtc);
        Assert.True(watched.ContentVersion > before.ContentVersion);
    }

    [PostgresFact]
    public async Task AFolderWatchedAgainDuringASyncDiscardsTheOldWatchResponseAndStartsFromASnapshot()
    {
        // Arrange
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.Mail.FolderSelection;
        await selection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("archive", Message("a1", "Unchanged"));
        await test.SyncAsync(test.OwnerId, alias);
        folders.BeforeRead = async (_, cursor) =>
        {
            if (cursor is not null)
            {
                folders.BeforeRead = null;
                await selection.SetWatchedAsync(alias, "archive", false, default);
                await selection.SetWatchedAsync(alias, "archive", true, default);
            }
        };

        // Act
        var outcome = await test.SyncAsync(test.OwnerId, alias);
        var rowsAfterRace = await FolderRowsAsync(test, test.OwnerId);
        var watchedAfterRace = await selection.GetWatchedAsync(alias, default);
        folders.Reads.Clear();
        await test.SyncAsync(test.OwnerId, alias);

        // Assert
        Assert.Equal("0 new, 0 updated, 0 removed", Assert.Single(outcome.Result.Summaries).Value);
        Assert.Empty(rowsAfterRace);
        Assert.Equal(InboxSyncStatus.NeverSynced, Assert.Single(watchedAfterRace).Status);
        Assert.Equal([("archive", null)], folders.Reads);
        Assert.Equal(["archive/a1"], await FolderRowsAsync(test, test.OwnerId));
    }

    private static async Task<List<string>> FolderRowsAsync(InboxDatabaseTest test, Guid ownerId)
    {
        await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(ownerId);
        return [.. (await db.Database.SqlQuery<string>(
                $"""SELECT "FolderId" || '/' || "ProviderMessageId" AS "Value" FROM mail.folder_messages WHERE "OwnerId" = {ownerId}""")
            .ToListAsync()).Order(StringComparer.Ordinal)];
    }

    private static async Task<string> Column(TayOsDbContext db, FormattableString sql) =>
        Assert.Single(await db.Database.SqlQuery<string>(sql).ToListAsync());

    /// <summary>
    /// An in-memory folder tree with per-folder change logs. Snapshot cursors are <c>full:seq:offset</c> and delta cursors
    /// <c>seq:n</c>, so each folder's reads show which cursor they resumed from.
    /// </summary>
    internal sealed class FakeFolders : IMailFoldersFeature
    {
        private readonly Dictionary<string, Dictionary<string, InboxMessage>> _contents = new(StringComparer.Ordinal);
        private readonly List<(long Sequence, string Folder, string Id)> _log = [];
        private readonly HashSet<string> _excluded = new(StringComparer.Ordinal);
        private long _sequence;

        public List<MailFolder> Tree { get; } = [];

        /// <summary>The folder synced as Sent, which isn't in <see cref="Tree"/> unless a test adds it.</summary>
        public string? SentFolderId { get; set; }
        public int PageSize { get; set; } = 50;
        public List<(string Folder, string? Cursor)> Reads { get; } = [];
        public Dictionary<string, AccountProviderFailure> Failures { get; } = new(StringComparer.Ordinal);

        /// <summary>Runs before each folder read, with the folder and cursor.</summary>
        public Func<string, string?, Task>? BeforeRead { get; set; }

        public static FakeFolders Standard()
        {
            var folders = new FakeFolders();
            folders.Tree.AddRange([
                new MailFolder("inbox", "Inbox", null, false, IsInbox: true),
                new MailFolder("archive", "Archive", null, true),
                new MailFolder("receipts", "Receipts", "archive", false),
                new MailFolder("spam", "Spam", null, false, CannotWatchReason: "Spam isn't synced.")
            ]);
            return folders;
        }

        public void Add(string folder, params InboxMessage[] messages)
        {
            foreach (var message in messages)
            {
                Contents(folder)[message.Id] = message;
                _log.Add((++_sequence, folder, message.Id));
            }
        }

        public void Remove(string folder, string id)
        {
            Contents(folder).Remove(id);
            _log.Add((++_sequence, folder, id));
        }

        public void Move(string from, string to, string id)
        {
            var message = Contents(from)[id];
            Remove(from, id);
            Add(to, message);
        }

        public void ExcludeFromSync(string observedFolder, string id)
        {
            _excluded.Add(id);
            _log.Add((++_sequence, observedFolder, id));
        }

        public Task<IReadOnlyList<MailFolder>> ListAsync(string? parentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MailFolder>>([.. Tree.Where(f => f.ParentId == parentId)]);

        public Exception? LookupFailure { get; set; }

        public Task<MailFolder?> GetAsync(string folderId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return LookupFailure is { } failure ? Task.FromException<MailFolder?>(failure)
                : Task.FromResult(Tree.FirstOrDefault(f => f.Id == folderId));
        }

        public async Task<MailFolderChanges> ReadChangesAsync(string folderId, string? cursor, CancellationToken ct)
        {
            Reads.Add((folderId, cursor));
            if (BeforeRead is { } before)
            {
                await before(folderId, cursor);
            }
            if (Failures.TryGetValue(folderId, out var failure))
            {
                throw new AccountProviderException(failure);
            }
            if (folderId != SentFolderId && Tree.All(f => f.Id != folderId))
            {
                throw new AccountProviderException(AccountProviderFailure.NotFound);
            }

            var parts = cursor?.Split(':') ?? ["full", _sequence.ToString(), "0"];
            if (parts[0] == "full")
            {
                var offset = int.Parse(parts[2]);
                var all = Contents(folderId).Values.Where(m => !_excluded.Contains(m.Id)).OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
                var page = all.Skip(offset).Take(PageSize).ToList();
                var more = offset + PageSize < all.Count;
                return new MailFolderChanges([.. page.Select(Read)], [],
                    more ? $"full:{parts[1]}:{offset + PageSize}" : $"seq:{parts[1]}", more, true);
            }

            var since = long.Parse(parts[1]);
            var changed = _log.Where(e => e.Sequence > since && e.Folder == folderId).Select(e => e.Id).Distinct().ToList();
            var contents = Contents(folderId);
            return new MailFolderChanges(
                [.. changed.Where(id => contents.ContainsKey(id) && !_excluded.Contains(id)).Select(id => Read(contents[id]))],
                [.. changed.Where(id => !contents.ContainsKey(id) || _excluded.Contains(id))], $"seq:{_sequence}", false, false)
                { RemovedFromAllFolders = [.. changed.Where(_excluded.Contains)] };
        }

        private MailFolderMessage Read(InboxMessage message) =>
            new(message, [.. _contents.Where(c => c.Value.ContainsKey(message.Id)).Select(c => c.Key)]);

        private Dictionary<string, InboxMessage> Contents(string folder) =>
            _contents.TryGetValue(folder, out var contents) ? contents : _contents[folder] = new(StringComparer.Ordinal);
    }
}
