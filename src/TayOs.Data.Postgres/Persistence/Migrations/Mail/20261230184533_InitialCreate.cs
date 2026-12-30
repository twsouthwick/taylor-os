using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Mail;

/// <inheritdoc />
internal partial class _20261230184533_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "mail");

        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:vector", ",,");

        migrationBuilder.CreateTable(
            name: "cleanup_instructions",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_instructions", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_cleanup_instructions_account_connections_OwnerId_MailboxAli~",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_cleanup_instructions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cleanup_plans",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Suggestions"),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConfirmedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ApplyJobId = table.Column<Guid>(type: "uuid", nullable: true),
                Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Omitted = table.Column<int>(type: "integer", nullable: false),
                SemanticModel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                SimilarityThreshold = table.Column<double>(type: "double precision", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_plans", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_cleanup_plans_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_messages",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                FolderName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                PendingFolderHandoff = table.Column<bool>(type: "boolean", nullable: false),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Preview = table.Column<string>(type: "text", nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                IsRead = table.Column<bool>(type: "boolean", nullable: false),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                HandledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ConversationId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Triage = table.Column<string>(type: "text", nullable: true),
                TriageStale = table.Column<bool>(type: "boolean", nullable: false),
                TriageNeedsYouGrant = table.Column<Guid>(type: "uuid", nullable: true),
                Attention = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Suggestion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                ClassificationRationale = table.Column<string>(type: "text", nullable: true),
                ClassifiedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_messages", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_inbox_messages_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_sender_preferences",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                KeepAlways = table.Column<bool>(type: "boolean", nullable: false),
                ApprovedCleanups = table.Column<int>(type: "integer", nullable: false),
                DeclinedCleanups = table.Column<int>(type: "integer", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_sender_preferences", x => new { x.OwnerId, x.MailboxAlias, x.SenderKey });
                table.ForeignKey(
                    name: "FK_inbox_sender_preferences_account_connections_OwnerId_Mailbo~",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_sync_states",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Cursor = table.Column<string>(type: "text", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CursorResets = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_sync_states", x => new { x.OwnerId, x.MailboxAlias });
                table.ForeignKey(
                    name: "FK_inbox_sync_states_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_triage_states",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                ConsentId = table.Column<Guid>(type: "uuid", nullable: true),
                ConsentVersion = table.Column<int>(type: "integer", nullable: true),
                SyncId = table.Column<Guid>(type: "uuid", nullable: true),
                SweepId = table.Column<Guid>(type: "uuid", nullable: true),
                CompletedSyncId = table.Column<Guid>(type: "uuid", nullable: true),
                AfterThread = table.Column<string>(type: "character varying(514)", maxLength: 514, nullable: true),
                ReportId = table.Column<Guid>(type: "uuid", nullable: true),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ReportedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastCompleteAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SweepError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Corrections = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_triage_states", x => new { x.OwnerId, x.MailboxAlias });
                table.ForeignKey(
                    name: "FK_inbox_triage_states_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "mailbox_selections",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_mailbox_selections", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_mailbox_selections_account_connections_OwnerId_ConnectionAl~",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_action_item_states",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                MissingSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_action_item_states", x => new { x.OwnerId, x.ItemKey });
                table.ForeignKey(
                    name: "FK_message_action_item_states_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_bodies",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Body = table.Column<string>(type: "text", nullable: true),
                Truncated = table.Column<bool>(type: "boolean", nullable: false),
                ReadAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_bodies", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_message_bodies_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_digest_threads",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ThreadKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false),
                NeedsYou = table.Column<bool>(type: "boolean", nullable: false),
                LatestActivityUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                SummarizedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_digest_threads", x => new { x.OwnerId, x.ThreadKey });
                table.ForeignKey(
                    name: "FK_message_digest_threads_account_connections_OwnerId_Connecti~",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_digests",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                GeneratedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Topics = table.Column<string>(type: "text", nullable: false),
                OmittedThreads = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_digests", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_message_digests_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "prepared_mailbox_operations",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                OperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Folder = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                MessageIds = table.Column<string>(type: "text", nullable: false),
                DestinationFolderId = table.Column<string>(type: "text", nullable: true),
                TargetFolderId = table.Column<string>(type: "text", nullable: true),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Summary = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConnectionRevision = table.Column<Guid>(type: "uuid", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_prepared_mailbox_operations", x => new { x.OwnerId, x.OperationId });
                table.ForeignKey(
                    name: "FK_prepared_mailbox_operations_account_connections",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sent_sync_states",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Cursor = table.Column<string>(type: "text", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CursorResets = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sent_sync_states", x => new { x.OwnerId, x.MailboxAlias });
                table.ForeignKey(
                    name: "FK_sent_sync_states_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "watched_folders",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                WatchedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                WatchId = table.Column<Guid>(type: "uuid", nullable: false),
                Cursor = table.Column<string>(type: "text", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CursorResets = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_watched_folders", x => new { x.OwnerId, x.MailboxAlias, x.FolderId });
                table.ForeignKey(
                    name: "FK_watched_folders_account_connections_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cleanup_plan_items",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                SourceFolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                SourceFolderName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DestinationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                GroupKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Similarity = table.Column<double>(type: "double precision", nullable: true),
                Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                Excluded = table.Column<bool>(type: "boolean", nullable: false),
                Declined = table.Column<bool>(type: "boolean", nullable: false),
                Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                OutcomeReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                UnsubscribeStatus = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                UnsubscribeEndpointProtected = table.Column<string>(type: "text", nullable: true),
                UnsubscribeDomain = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: true),
                UnsubscribeSelected = table.Column<bool>(type: "boolean", nullable: false),
                UnsubscribeOutcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_plan_items", x => new { x.OwnerId, x.PlanId, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_cleanup_plan_items_cleanup_plans_OwnerId_PlanId",
                    columns: x => new { x.OwnerId, x.PlanId },
                    principalSchema: "mail",
                    principalTable: "cleanup_plans",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_embeddings",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_embeddings", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_message_embeddings_inbox_messages_OwnerId_MailboxAlias_Prov~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId },
                    principalSchema: "mail",
                    principalTable: "inbox_messages",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "ProviderMessageId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_keep_vectors",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false),
                LearnedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_keep_vectors", x => new { x.OwnerId, x.MailboxAlias, x.SenderKey, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_inbox_keep_vectors_inbox_sender_preferences_OwnerId_Mailbox~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.SenderKey },
                    principalSchema: "mail",
                    principalTable: "inbox_sender_preferences",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "SenderKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_action_items",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                ThreadKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Action = table.Column<string>(type: "text", nullable: false),
                AskedOf = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                Ordinal = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_action_items", x => new { x.OwnerId, x.ItemKey });
                table.ForeignKey(
                    name: "FK_message_action_items_message_digest_threads_OwnerId_ThreadK~",
                    columns: x => new { x.OwnerId, x.ThreadKey },
                    principalSchema: "mail",
                    principalTable: "message_digest_threads",
                    principalColumns: new[] { "OwnerId", "ThreadKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sent_messages",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Preview = table.Column<string>(type: "text", nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ConversationId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sent_messages", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_sent_messages_sent_sync_states_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalSchema: "mail",
                    principalTable: "sent_sync_states",
                    principalColumns: new[] { "OwnerId", "MailboxAlias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "folder_messages",
            schema: "mail",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FolderId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Preview = table.Column<string>(type: "text", nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                IsRead = table.Column<bool>(type: "boolean", nullable: false),
                ConversationId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_folder_messages", x => new { x.OwnerId, x.MailboxAlias, x.FolderId, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_folder_messages_watched_folders_OwnerId_MailboxAlias_Folder~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.FolderId },
                    principalSchema: "mail",
                    principalTable: "watched_folders",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "FolderId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_instructions_OwnerId_MailboxAlias",
            schema: "mail",
            table: "cleanup_instructions",
            columns: new[] { "OwnerId", "MailboxAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_CreatedAtUtc",
            schema: "mail",
            table: "cleanup_plans",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_OwnerId_ApplyJobId",
            schema: "mail",
            table: "cleanup_plans",
            columns: new[] { "OwnerId", "ApplyJobId" },
            unique: true,
            filter: "\"ApplyJobId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_OwnerId_MailboxAlias_CreatedAtUtc",
            schema: "mail",
            table: "cleanup_plans",
            columns: new[] { "OwnerId", "MailboxAlias", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_folder_messages_OwnerId_MailboxAlias_FolderId_ReceivedAtUtc",
            schema: "mail",
            table: "folder_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "FolderId", "ReceivedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_folder_messages_OwnerId_MailboxAlias_ProviderMessageId",
            schema: "mail",
            table: "folder_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ProviderMessageId" });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_MailboxAlias_ConversationId",
            schema: "mail",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ConversationId" });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_ReceivedAtUtc",
            schema: "mail",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "ReceivedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_mailbox_selections_OwnerId_ConnectionAlias",
            schema: "mail",
            table: "mailbox_selections",
            columns: new[] { "OwnerId", "ConnectionAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_message_action_items_OwnerId_ThreadKey",
            schema: "mail",
            table: "message_action_items",
            columns: new[] { "OwnerId", "ThreadKey" });

        migrationBuilder.CreateIndex(
            name: "IX_message_digest_threads_OwnerId_ConnectionAlias",
            schema: "mail",
            table: "message_digest_threads",
            columns: new[] { "OwnerId", "ConnectionAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_ExpiresAtUtc",
            schema: "mail",
            table: "prepared_mailbox_operations",
            column: "ExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_OwnerId_ExpiresAtUtc",
            schema: "mail",
            table: "prepared_mailbox_operations",
            columns: new[] { "OwnerId", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_OwnerId_MailboxAlias",
            schema: "mail",
            table: "prepared_mailbox_operations",
            columns: new[] { "OwnerId", "MailboxAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_sent_messages_OwnerId_MailboxAlias_ConversationId",
            schema: "mail",
            table: "sent_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ConversationId" });

        migrationBuilder.CreateIndex(
            name: "IX_sent_messages_OwnerId_ReceivedAtUtc",
            schema: "mail",
            table: "sent_messages",
            columns: new[] { "OwnerId", "ReceivedAtUtc" });

        // The column supports different dimensions; pgvector needs a fixed dimension for an HNSW index.
        migrationBuilder.Sql("""
            CREATE INDEX "IX_message_embeddings_vector_1536_hnsw"
            ON mail.message_embeddings USING hnsw (("Vector"::vector(1536)) vector_cosine_ops)
            WHERE "Dimensions" = 1536;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cleanup_instructions",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "cleanup_plan_items",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "folder_messages",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "inbox_keep_vectors",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "inbox_sync_states",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "inbox_triage_states",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "mailbox_selections",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "message_action_item_states",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "message_action_items",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "message_bodies",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "message_digests",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "message_embeddings",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "prepared_mailbox_operations",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "sent_messages",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "cleanup_plans",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "watched_folders",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "inbox_sender_preferences",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "message_digest_threads",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "inbox_messages",
            schema: "mail");

        migrationBuilder.DropTable(
            name: "sent_sync_states",
            schema: "mail");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
    }
}
