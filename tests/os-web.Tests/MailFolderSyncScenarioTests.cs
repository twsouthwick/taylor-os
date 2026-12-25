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
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        var raw = new FakeFolderBody();
        test.Provider.Folders = _ => folders;
        test.Provider.RawMessages = _ => raw;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", true, default));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "archive", true, default));
        folders.Add("receipts", Message("r1", "50%_ off"), Message("r2", "50XY off", isRead: true), Message("r3", "Receipt"));
        folders.Add("archive", Message("a1", "50%_ off"));
        await test.SyncAsync(test.OwnerId, alias);

        var browsing = test.Alice.GetRequiredService<ITayOsUser>().Mail.Folders;
        var key = new MailFolderKey(alias, "receipts");
        Assert.Equal([("archive", 1), ("receipts", 2)],
            (await browsing.ListAsync(default)).Select(f => (f.Key.FolderId, f.UnreadCount)));
        Assert.Equal(["Archive", "Receipts"], (await browsing.GetPathAsync(key, default))!.Select(f => f.Name));
        folders.LookupFailure = new HttpRequestException();
        Assert.Null(await browsing.GetPathAsync(key, default));
        folders.LookupFailure = new TaskCanceledException();
        Assert.Null(await browsing.GetPathAsync(key, default));
        folders.LookupFailure = null;
        var page = await browsing.SearchAsync(key, " OFF ", 1, 1, default);
        Assert.Equal(2, page.Total);
        Assert.Equal("r2", Assert.Single(page.Messages).Id);
        Assert.Equal("r1", Assert.Single((await browsing.SearchAsync(key, "%_", 0, 10, default)).Messages).Id);
        Assert.Equal("r2", Assert.Single((await browsing.SearchAsync(key, "r2@example.test", 0, 10, default)).Messages).Id);
        Assert.Null(await browsing.ReadAsync(key, "a1", default));

        var other = test.Bob.GetRequiredService<ITayOsUser>().Mail.Folders;
        Assert.Empty(await other.ListAsync(default));
        Assert.Empty((await other.SearchAsync(key, "", 0, 10, default)).Messages);
        Assert.Null(await other.ReadAsync(key, "r1", default));
        Assert.Equal(0, raw.Reads);

        var reading = Assert.IsType<SavedFolderReading>(await browsing.ReadAsync(key, "r1", default));
        Assert.False(reading.IsPreview);
        Assert.Equal("Your receipt is ready.", reading.Text?.Trim());
        Assert.False(reading.Message.IsRead);
        Assert.Equal(1, raw.Reads);

        raw.Result = RawMessage.TooLarge;
        var preview = Assert.IsType<SavedFolderReading>(await browsing.ReadAsync(key, "r1", default));
        Assert.True(preview.IsPreview);
        Assert.Equal("Preview of 50%_ off", preview.Text);
        foreach (var failure in new Exception[] { new HttpRequestException(), new TaskCanceledException() })
        {
            raw.Failure = failure;
            Assert.Equal(preview, await browsing.ReadAsync(key, "r1", default));
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browsing.GetPathAsync(key, canceled.Token));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", false, default));
        Assert.Null(await browsing.ReadPreviewAsync(key, "r1", default));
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
    public async Task TheSelectionIsSavedPerAccountAndEachFolderSyncsFromItsOwnCursor()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        folders.Add("archive", Message("a1", "Old invoice"), Message("a2", "Trip"), Message("a3", "Plans"));
        folders.Add("receipts", Message("r1", "Receipt"));

        // Existing accounts sync only the Inbox until folders are chosen.
        Assert.Equal("0 new, 0 updated, 0 removed", Assert.Single((await test.SyncAsync(test.OwnerId, alias)).Result.Summaries).Value);
        Assert.Empty(folders.Reads);

        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        Assert.Equal([("inbox", true), ("archive", false), ("spam", false)],
            (await selection.ListAsync(alias, null, default))!.Select(e => (e.Folder.Id, e.IsWatched)));
        Assert.Equal(MailFolderWatchResult.CannotWatch, await selection.SetWatchedAsync(alias, "inbox", true, default));
        Assert.Equal(MailFolderWatchResult.CannotWatch, await selection.SetWatchedAsync(alias, "spam", true, default));
        Assert.Equal(MailFolderWatchResult.FolderNotFound, await selection.SetWatchedAsync(alias, "missing", true, default));
        Assert.Equal(MailFolderWatchResult.AccountNotFound, await selection.SetWatchedAsync("not-connected", "archive", true, default));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", true, default));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "archive", true, default));

        var watched = await selection.GetWatchedAsync(alias, default);
        Assert.Equal([("archive", "Archive"), ("receipts", "Receipts")], watched.Select(f => (f.Id, f.DisplayName)));
        Assert.All(watched, f => Assert.Equal(InboxSyncStatus.NeverSynced, f.Status));
        Assert.Equal([("receipts", true)], (await selection.ListAsync(alias, "archive", default))!.Select(e => (e.Folder.Id, e.IsWatched)));
        // The selection belongs to the current user's account.
        Assert.Empty(await test.Bob.GetRequiredService<ITayOsUser>().Mail.FolderSelection.GetWatchedAsync(alias, default));

        folders.PageSize = 2;
        var first = await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal("0 new, 0 updated, 0 removed; 2 folders synced", Assert.Single(first.Result.Summaries).Value);
        Assert.Equal([("receipts", null), ("archive", null), ("archive", "full")], folders.Reads.Select(r => (r.Folder, Prefix(r.Cursor))));
        Assert.Equal(["archive/a1", "archive/a2", "archive/a3", "receipts/r1"], await RowsAsync(test, test.OwnerId));
        Assert.All(await selection.GetWatchedAsync(alias, default), f => Assert.Equal(InboxSyncStatus.Succeeded, f.Status));
        Assert.Empty(await RowsAsync(test, test.OtherOwnerId));

        folders.Reads.Clear();
        folders.Add("receipts", Message("r2", "Second receipt"));
        folders.Add("archive", Message("a2", "Trip moved"));
        folders.Remove("archive", "a1");
        var second = await test.SyncAsync(test.OwnerId, alias);

        Assert.Equal([("receipts", "seq"), ("archive", "seq")], folders.Reads.Select(r => (r.Folder, Prefix(r.Cursor))));
        Assert.Equal(["archive/a2", "archive/a3", "receipts/r1", "receipts/r2"], await RowsAsync(test, test.OwnerId));
        await using var db = await test.Services.GetRequiredService<OwnerContexts>().CreateDbContextAsync(test.OwnerId);
        Assert.Equal("Trip moved", await Column(db, $"""SELECT "Subject" AS "Value" FROM mail.folder_messages WHERE "ProviderMessageId" = 'a2'"""));
        // Previews and cursors are saved protected.
        Assert.DoesNotContain("Preview of", await Column(db, $"""SELECT "Preview" AS "Value" FROM mail.folder_messages WHERE "ProviderMessageId" = 'r1'"""));
        Assert.DoesNotContain("seq:", await Column(db, $"""SELECT "Cursor" AS "Value" FROM mail.watched_folders WHERE "FolderId" = 'archive'"""));
        Assert.Empty(test.Provider.AttemptedWrites);
    }

    [PostgresFact]
    public async Task InboxAndFolderDeltasLeaveUnmentionedSavedMessagesUnreadAndUnchanged()
    {
        var reads = new MailMessageReads();
        await using var test = await CreateAsync(postgres, services => services.AddSingleton<IInterceptor>(reads));
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "archive", true, default));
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
        await test.SyncAsync(test.OwnerId, alias);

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

    [PostgresFact]
    public async Task AMovedMessageKeepsOneRowAndUnwatchingRemovesTheFolderAndItsMessages()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        folders.Tree.Add(new MailFolder("projects", "Projects", null, false));
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "archive", true, default));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "projects", true, default));
        folders.Add("projects", Message("m1", "Moving"), Message("m2", "Labelled twice"));
        folders.Add("archive", Message("m2", "Labelled twice"));
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal(["archive/m2", "projects/m1", "projects/m2"], await RowsAsync(test, test.OwnerId));
        var overview = await test.Inbox.GetOverviewAsync(new(), default);
        Assert.Equal(2, overview.Messages.Count);
        // Watched-folder mail is triaged but isn't in the plain Inbox list.
        Assert.Equal((0, 0), (overview.Inbox.Total, overview.Inbox.Messages.Count));

        // Archive syncs first, so its new copy replaces the Projects row before Projects reports the move.
        folders.Move("projects", "archive", "m1");
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal(["archive/m1", "archive/m2", "projects/m2"], await RowsAsync(test, test.OwnerId));
        Assert.Equal("Archive", (await test.Inbox.GetOverviewAsync(new(), default)).Messages.Single(m => m.MessageId == "m1").FolderName);

        // Moving back: Archive reports the removal first, then Projects adds it.
        Assert.True(await test.Inbox.SetHandledAsync(alias, "m1", true, default));
        var before = (await test.Inbox.GetOverviewAsync(new(), default)).Messages.Single(m => m.MessageId == "m1");
        folders.Move("archive", "projects", "m1");
        folders.BeforeRead = async (folder, _) =>
        {
            if (folder == "projects")
                Assert.DoesNotContain((await test.Inbox.GetOverviewAsync(new(), default)).Messages, m => m.MessageId == "m1");
        };
        await test.SyncAsync(test.OwnerId, alias);
        folders.BeforeRead = null;
        Assert.Equal(["archive/m2", "projects/m1", "projects/m2"], await RowsAsync(test, test.OwnerId));
        var after = (await test.Inbox.GetOverviewAsync(new(), default)).Messages.Single(m => m.MessageId == "m1");
        Assert.Equal(("Projects", before.HandledAtUtc, before.ContentVersion + 1), (after.FolderName, after.HandledAtUtc, after.ContentVersion));

        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "projects", false, default));
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "projects", false, default));
        Assert.Equal(["archive/m2"], await RowsAsync(test, test.OwnerId));
        Assert.Equal("m2", Assert.Single((await test.Inbox.GetOverviewAsync(new(), default)).Messages).MessageId);
        Assert.Equal(["archive"], (await selection.GetWatchedAsync(alias, default)).Select(f => f.Id));

        folders.Reads.Clear();
        folders.Add("projects", Message("m3", "Not synced"));
        Assert.EndsWith("; 1 folder synced", Assert.Single((await test.SyncAsync(test.OwnerId, alias)).Result.Summaries).Value);
        Assert.Equal(["archive"], folders.Reads.Select(r => r.Folder));
        Assert.Equal(["archive/m2"], await RowsAsync(test, test.OwnerId));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InboxHandoffPreservesHandledStateEvenWhenTheDestinationHasNotSynced(bool overlappingLabel)
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, mailbox) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        Assert.Equal(MailFolderWatchResult.Saved, await selection.SetWatchedAsync(alias, "receipts", true, default));
        var message = Message("m1", "Labelled receipt");
        if (overlappingLabel) folders.Add("receipts", message);
        folders.Add("INBOX", message);
        test.Provider.Deliver(mailbox, message);
        await test.SyncAsync(test.OwnerId, alias);
        Assert.True(await test.Inbox.SetHandledAsync(alias, message.Id, true, default));
        var inbox = Assert.Single((await test.Inbox.GetOverviewAsync(new(), default)).Messages);
        Assert.Null(inbox.FolderName);

        folders.Remove("INBOX", message.Id);
        if (!overlappingLabel) folders.Add("receipts", message);
        test.Provider.RemoveFromInbox(mailbox, message.Id);
        await test.SyncAsync(test.OwnerId, alias);
        var watched = Assert.Single((await test.Inbox.GetOverviewAsync(new(), default)).Messages);
        Assert.Equal((inbox.MessageId, "Receipts"), (watched.MessageId, watched.FolderName));
        Assert.Equal(inbox.HandledAtUtc, watched.HandledAtUtc);
        Assert.True(watched.ContentVersion > inbox.ContentVersion);
    }

    [PostgresFact]
    public async Task AGlobalRemovalClearsOtherWatchedMembershipsWithoutWaitingForTheirDeltas()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        await selection.SetWatchedAsync(alias, "archive", true, default);
        await selection.SetWatchedAsync(alias, "receipts", true, default);
        var message = Message("m1", "Labelled twice");
        folders.Add("archive", message);
        folders.Add("receipts", message);
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal(["archive/m1", "receipts/m1"], await RowsAsync(test, test.OwnerId));

        folders.ExcludeFromSync("archive", message.Id);
        await test.SyncAsync(test.OwnerId, alias);

        Assert.Empty(await RowsAsync(test, test.OwnerId));
        Assert.Empty((await test.Inbox.GetOverviewAsync(new(), default)).Messages);
    }

    [PostgresFact]
    public async Task AFolderFailureIsRecordedOnThatFolderAndKeepsItsLastGoodCopy()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        await selection.SetWatchedAsync(alias, "archive", true, default);
        await selection.SetWatchedAsync(alias, "receipts", true, default);
        folders.Add("archive", Message("a1", "Kept"));
        folders.Add("receipts", Message("r1", "Kept"));
        await test.SyncAsync(test.OwnerId, alias);
        var good = (await selection.GetWatchedAsync(alias, default)).Single(f => f.Id == "archive");

        // A throttled folder stops the folder sync, is recorded on that folder and is retried; the Inbox stays synced.
        folders.Reads.Clear();
        folders.Failures["archive"] = AccountProviderFailure.Throttled;
        await Assert.ThrowsAsync<TransientJobException>(() => test.SyncAsync(test.OwnerId, alias));
        Assert.Equal(["archive"], folders.Reads.Select(r => r.Folder));
        var throttled = (await selection.GetWatchedAsync(alias, default)).Single(f => f.Id == "archive");
        Assert.Equal((InboxSyncStatus.Failed, "The provider asked Taylor OS to slow down. Sync will retry.", good.LastSuccessAtUtc),
            (throttled.Status, throttled.LastError, throttled.LastSuccessAtUtc));
        Assert.Equal(InboxSyncStatus.Succeeded, Assert.Single((await test.Inbox.GetOverviewAsync(new InboxQuery(), default)).Mailboxes).Status);
        Assert.Equal(["archive/a1", "receipts/r1"], await RowsAsync(test, test.OwnerId));

        // A folder deleted at the provider is recorded without failing the sync again and again.
        folders.Failures.Clear();
        folders.Tree.RemoveAll(f => f.Id == "receipts");
        var outcome = await test.SyncAsync(test.OwnerId, alias);
        Assert.EndsWith("; 1 folder synced, 1 failed", Assert.Single(outcome.Result.Summaries).Value);
        var missing = (await selection.GetWatchedAsync(alias, default)).Single(f => f.Id == "receipts");
        Assert.Equal((InboxSyncStatus.Failed, "This folder no longer exists in the mailbox."), (missing.Status, missing.LastError));
        Assert.Equal(["archive/a1", "receipts/r1"], await RowsAsync(test, test.OwnerId));

        // A rejected grant needs a reconnect; the folder that hit it shows that too.
        folders.Failures["archive"] = AccountProviderFailure.ReconnectRequired;
        await Assert.ThrowsAsync<JobReconnectException>(() => test.SyncAsync(test.OwnerId, alias));
        var reconnect = (await selection.GetWatchedAsync(alias, default)).Single(f => f.Id == "archive");
        Assert.Equal((InboxSyncStatus.Reconnect, "Reconnect the account to resume folder sync."), (reconnect.Status, reconnect.LastError));
    }

    [PostgresFact]
    public async Task AFolderWatchedAgainDuringASyncStartsFromASnapshot()
    {
        await using var test = await InboxDatabaseTest.CreateAsync(postgres);
        var folders = FakeFolders.Standard();
        test.Provider.Folders = _ => folders;
        var (alias, _) = await test.ConnectAsync(test.OwnerId, ConnectedAccountProviders.Google, "alice");
        var selection = test.Alice.GetRequiredService<ITayOsUser>().Mail.FolderSelection;
        await selection.SetWatchedAsync(alias, "archive", true, default);
        folders.Add("archive", Message("a1", "Unchanged"));
        await test.SyncAsync(test.OwnerId, alias);

        // The owner unwatches and watches the folder again while its incremental read is in flight.
        folders.BeforeRead = async (_, cursor) =>
        {
            if (cursor is not null)
            {
                folders.BeforeRead = null;
                await selection.SetWatchedAsync(alias, "archive", false, default);
                await selection.SetWatchedAsync(alias, "archive", true, default);
            }
        };
        Assert.Equal("0 new, 0 updated, 0 removed", Assert.Single((await test.SyncAsync(test.OwnerId, alias)).Result.Summaries).Value);
        Assert.Empty(await RowsAsync(test, test.OwnerId));
        Assert.Equal(InboxSyncStatus.NeverSynced, Assert.Single(await selection.GetWatchedAsync(alias, default)).Status);

        // The earlier watch's cursor wasn't saved, so the new watch takes a snapshot and restores the unchanged message.
        folders.Reads.Clear();
        await test.SyncAsync(test.OwnerId, alias);
        Assert.Equal([("archive", null)], folders.Reads);
        Assert.Equal(["archive/a1"], await RowsAsync(test, test.OwnerId));
    }

    private static string? Prefix(string? cursor) => cursor?.Split(':')[0];

    private static async Task<List<string>> RowsAsync(InboxDatabaseTest test, Guid ownerId)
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
