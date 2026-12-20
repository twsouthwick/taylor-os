using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220074704_MoveMailToModule : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cleanup_instructions");

        migrationBuilder.DropTable(
            name: "cleanup_plan_items");

        migrationBuilder.DropTable(
            name: "inbox_keep_vectors");

        migrationBuilder.DropTable(
            name: "inbox_sync_states");

        migrationBuilder.DropTable(
            name: "inbox_triage_states");

        migrationBuilder.DropTable(
            name: "message_action_item_states");

        migrationBuilder.DropTable(
            name: "message_action_items");

        migrationBuilder.DropTable(
            name: "message_digests");

        migrationBuilder.DropTable(
            name: "message_embeddings");

        migrationBuilder.DropTable(
            name: "prepared_mailbox_operations");

        migrationBuilder.DropTable(
            name: "cleanup_plans");

        migrationBuilder.DropTable(
            name: "inbox_sender_preferences");

        migrationBuilder.DropTable(
            name: "message_digest_threads");

        migrationBuilder.DropTable(
            name: "inbox_messages");

        migrationBuilder.DropIndex(
            name: "IX_account_connections_OwnerId_IsSelected",
            table: "account_connections");

        migrationBuilder.DropColumn(
            name: "CleanupEnabled",
            table: "connected_accounts");

        migrationBuilder.DropColumn(
            name: "IsSelected",
            table: "account_connections");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:vector", ",,");

        migrationBuilder.AddColumn<bool>(
            name: "CleanupEnabled",
            table: "connected_accounts",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "IsSelected",
            table: "account_connections",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "cleanup_instructions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false)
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ApplyJobId = table.Column<Guid>(type: "uuid", nullable: true),
                ConfirmedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Digest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Omitted = table.Column<int>(type: "integer", nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SemanticModel = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                SimilarityThreshold = table.Column<double>(type: "double precision", nullable: true),
                Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false, defaultValue: "Suggestions"),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false)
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Attention = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                ClassificationRationale = table.Column<string>(type: "text", nullable: true),
                ClassifiedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                ConversationId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true, collation: "C"),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                HandledAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                IsRead = table.Column<bool>(type: "boolean", nullable: false),
                Preview = table.Column<string>(type: "text", nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                Suggestion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                Triage = table.Column<string>(type: "text", nullable: true),
                TriageNeedsYouGrant = table.Column<Guid>(type: "uuid", nullable: true),
                TriageStale = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ApprovedCleanups = table.Column<int>(type: "integer", nullable: false),
                DeclinedCleanups = table.Column<int>(type: "integer", nullable: false),
                KeepAlways = table.Column<bool>(type: "boolean", nullable: false),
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Cursor = table.Column<string>(type: "text", nullable: true),
                CursorResets = table.Column<int>(type: "integer", nullable: false),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                LastSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                AfterThread = table.Column<string>(type: "character varying(514)", maxLength: 514, nullable: true),
                CompletedSyncId = table.Column<Guid>(type: "uuid", nullable: true),
                ConsentId = table.Column<Guid>(type: "uuid", nullable: true),
                Corrections = table.Column<string>(type: "text", nullable: true),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                LastCompleteAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ReportId = table.Column<Guid>(type: "uuid", nullable: true),
                ReportedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                SweepError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                SweepId = table.Column<Guid>(type: "uuid", nullable: true),
                SyncId = table.Column<Guid>(type: "uuid", nullable: true)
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
            name: "message_action_item_states",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                MissingSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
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
            name: "message_digest_threads",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ThreadKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                LatestActivityUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                NeedsYou = table.Column<bool>(type: "boolean", nullable: false),
                PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                SummarizedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false)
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                GeneratedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                OmittedThreads = table.Column<int>(type: "integer", nullable: false),
                PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Topics = table.Column<string>(type: "text", nullable: false)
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                OperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ConnectionRevision = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                DestinationFolderId = table.Column<string>(type: "text", nullable: true),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Folder = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                MessageIds = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Summary = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                TargetFolderId = table.Column<string>(type: "text", nullable: true),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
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
            name: "cleanup_plan_items",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Declined = table.Column<bool>(type: "boolean", nullable: false),
                DestinationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Excluded = table.Column<bool>(type: "boolean", nullable: false),
                GroupKey = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                OutcomeReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                ReceivedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Sender = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Similarity = table.Column<double>(type: "double precision", nullable: true),
                Subject = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_plan_items", x => new { x.OwnerId, x.PlanId, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_cleanup_plan_items_cleanup_plans_OwnerId_PlanId",
                    columns: x => new { x.OwnerId, x.PlanId },
                    principalTable: "cleanup_plans",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_embeddings",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_embeddings", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_message_embeddings_inbox_messages_OwnerId_MailboxAlias_Prov~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId },
                    principalTable: "inbox_messages",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "ProviderMessageId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "inbox_keep_vectors",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                LearnedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_keep_vectors", x => new { x.OwnerId, x.MailboxAlias, x.SenderKey, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_inbox_keep_vectors_inbox_sender_preferences_OwnerId_Mailbox~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.SenderKey },
                    principalTable: "inbox_sender_preferences",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "SenderKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_action_items",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Action = table.Column<string>(type: "text", nullable: false),
                AskedOf = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                Ordinal = table.Column<int>(type: "integer", nullable: false),
                ThreadKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_action_items", x => new { x.OwnerId, x.ItemKey });
                table.ForeignKey(
                    name: "FK_message_action_items_message_digest_threads_OwnerId_ThreadK~",
                    columns: x => new { x.OwnerId, x.ThreadKey },
                    principalTable: "message_digest_threads",
                    principalColumns: new[] { "OwnerId", "ThreadKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_account_connections_OwnerId_IsSelected",
            table: "account_connections",
            columns: new[] { "OwnerId", "IsSelected" },
            unique: true,
            filter: "\"IsSelected\" = true");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_instructions_OwnerId_MailboxAlias",
            table: "cleanup_instructions",
            columns: new[] { "OwnerId", "MailboxAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_CreatedAtUtc",
            table: "cleanup_plans",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_OwnerId_ApplyJobId",
            table: "cleanup_plans",
            columns: new[] { "OwnerId", "ApplyJobId" },
            unique: true,
            filter: "\"ApplyJobId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_plans_OwnerId_MailboxAlias_CreatedAtUtc",
            table: "cleanup_plans",
            columns: new[] { "OwnerId", "MailboxAlias", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_MailboxAlias_ConversationId",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ConversationId" });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_ReceivedAtUtc",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "ReceivedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_message_action_items_OwnerId_ThreadKey",
            table: "message_action_items",
            columns: new[] { "OwnerId", "ThreadKey" });

        migrationBuilder.CreateIndex(
            name: "IX_message_digest_threads_OwnerId_ConnectionAlias",
            table: "message_digest_threads",
            columns: new[] { "OwnerId", "ConnectionAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_ExpiresAtUtc",
            table: "prepared_mailbox_operations",
            column: "ExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_OwnerId_ExpiresAtUtc",
            table: "prepared_mailbox_operations",
            columns: new[] { "OwnerId", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_OwnerId_MailboxAlias",
            table: "prepared_mailbox_operations",
            columns: new[] { "OwnerId", "MailboxAlias" });
    }
}
