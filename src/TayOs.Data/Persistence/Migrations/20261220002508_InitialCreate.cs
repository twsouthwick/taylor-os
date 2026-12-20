using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using Pgvector;
using TayOs.Data;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220002508_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:vector", ",,");

        migrationBuilder.CreateTable(
            name: "data_protection_keys",
            columns: table => new
            {
                FriendlyName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Xml = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_data_protection_keys", x => x.FriendlyName);
            });

        migrationBuilder.CreateTable(
            name: "owners",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_owners", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "account_connections",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                IsSelected = table.Column<bool>(type: "boolean", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_account_connections", x => new { x.OwnerId, x.Alias });
                table.ForeignKey(
                    name: "FK_account_connections_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "app_users",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_app_users", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_app_users_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "connection_cache_generations",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connection_cache_generations", x => new { x.OwnerId, x.ConnectionId });
                table.ForeignKey(
                    name: "FK_connection_cache_generations_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_action_item_states",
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
            name: "message_digests",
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
            name: "news_entries",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FeedTitle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                Excerpt = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                PublishedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ArticleStatus = table.Column<int>(type: "integer", nullable: true),
                ArticleReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ArticleText = table.Column<string>(type: "character varying(32768)", maxLength: 32768, nullable: true),
                ArticleTitle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ArticleAuthor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ArticlePublishedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ArticleRetryAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ArticleCredentialOrigin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true, collation: "C"),
                ArticlePublisherId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true, collation: "C"),
                FromPrivateFeed = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_entries", x => new { x.OwnerId, x.SubscriptionId, x.Key });
                table.ForeignKey(
                    name: "FK_news_entries_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "news_opml_lists",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                LastSuccessfulSyncAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SyncError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ValidatorUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                ETag = table.Column<string>(type: "text", nullable: true),
                LastModified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DocumentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_opml_lists", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_news_opml_lists_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "news_preferences",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<int>(type: "integer", nullable: false),
                Value = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false, collation: "C"),
                Weight = table.Column<int>(type: "integer", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_preferences", x => new { x.OwnerId, x.Kind, x.Value });
                table.ForeignKey(
                    name: "FK_news_preferences_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "news_publisher_sessions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PublisherId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Status = table.Column<int>(type: "integer", nullable: false),
                ProtectedState = table.Column<byte[]>(type: "bytea", nullable: true),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AllowRemoteArticleText = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_publisher_sessions", x => new { x.OwnerId, x.PublisherId });
                table.ForeignKey(
                    name: "FK_news_publisher_sessions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "news_publishers",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PublisherId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                SignInUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                NavigationOrigins = table.Column<string[]>(type: "text[]", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_publishers", x => new { x.OwnerId, x.PublisherId });
                table.ForeignKey(
                    name: "FK_news_publishers_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cleanup_instructions",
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
            name: "connected_accounts",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                ProviderAccountId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ProtectedTokens = table.Column<byte[]>(type: "bytea", nullable: false),
                CleanupEnabled = table.Column<bool>(type: "boolean", nullable: false),
                Capabilities = table.Column<int>(type: "integer", nullable: false),
                ExcludedCalendarIds = table.Column<string>(type: "jsonb", nullable: true),
                CalendarSyncedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connected_accounts", x => new { x.OwnerId, x.Provider, x.ProviderAccountId });
                table.ForeignKey(
                    name: "FK_connected_accounts_account_connections_OwnerId_ConnectionId",
                    columns: x => new { x.OwnerId, x.ConnectionId },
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
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                GrantRevision = table.Column<Guid>(type: "uuid", nullable: false),
                ConsentId = table.Column<Guid>(type: "uuid", nullable: true),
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
            name: "jobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Lane = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Payload = table.Column<string>(type: "jsonb", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                ReplaySafe = table.Column<bool>(type: "boolean", nullable: false),
                Progress = table.Column<int>(type: "integer", nullable: false),
                Checkpoint = table.Column<int>(type: "integer", nullable: false),
                Message = table.Column<string>(type: "text", nullable: false),
                Result = table.Column<string>(type: "jsonb", nullable: true),
                Error = table.Column<string>(type: "text", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                AvailableAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                CancelRequested = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_jobs", x => x.Id);
                table.UniqueConstraint("AK_jobs_OwnerId_Id", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_jobs_account_connections_OwnerId_ConnectionAlias",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_jobs_owners_OwnerId",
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
            name: "prepared_mailbox_operations",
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
            name: "news_subscriptions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                FeedUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                SiteUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                Group = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                IsPaused = table.Column<bool>(type: "boolean", nullable: false),
                FeedSignInRequired = table.Column<bool>(type: "boolean", nullable: false),
                CredentialRevision = table.Column<Guid>(type: "uuid", nullable: false),
                LastSuccessfulRefreshAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RefreshError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                RefreshErrorIsTransient = table.Column<bool>(type: "boolean", nullable: false),
                ValidatorUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                ETag = table.Column<string>(type: "text", nullable: true),
                LastModified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DocumentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                LastRefreshExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                LastRefreshJobId = table.Column<Guid>(type: "uuid", nullable: true),
                LastRefreshChangedEntries = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                OpmlListId = table.Column<Guid>(type: "uuid", nullable: true),
                OpmlEntryUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_subscriptions", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_news_subscriptions_news_opml_lists_OwnerId_OpmlListId",
                    columns: x => new { x.OwnerId, x.OpmlListId },
                    principalTable: "news_opml_lists",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_news_subscriptions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "cleanup_plan_items",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PlanId = table.Column<Guid>(type: "uuid", nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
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
                OutcomeReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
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
                    principalTable: "inbox_sender_preferences",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "SenderKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "copilot_sessions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Attempt = table.Column<int>(type: "integer", nullable: false),
                Agent = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                EndedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_copilot_sessions", x => x.Id);
                table.UniqueConstraint("AK_copilot_sessions_OwnerId_Id", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_copilot_sessions_jobs_OwnerId_JobId",
                    columns: x => new { x.OwnerId, x.JobId },
                    principalTable: "jobs",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_copilot_sessions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "job_request_aliases",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_job_request_aliases", x => new { x.OwnerId, x.IdempotencyKey });
                table.ForeignKey(
                    name: "FK_job_request_aliases_jobs_JobId",
                    column: x => x.JobId,
                    principalTable: "jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_job_request_aliases_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_action_items",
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
                    principalTable: "message_digest_threads",
                    principalColumns: new[] { "OwnerId", "ThreadKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "news_credentials",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                Use = table.Column<int>(type: "integer", nullable: false),
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Status = table.Column<int>(type: "integer", nullable: false),
                ProtectedCredential = table.Column<byte[]>(type: "bytea", nullable: true),
                AllowRemoteArticleText = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_credentials", x => new { x.OwnerId, x.SubscriptionId, x.Use });
                table.ForeignKey(
                    name: "FK_news_credentials_news_subscriptions_OwnerId_SubscriptionId",
                    columns: x => new { x.OwnerId, x.SubscriptionId },
                    principalTable: "news_subscriptions",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "copilot_session_events",
            columns: table => new
            {
                SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                TimestampUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Payload = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_copilot_session_events", x => new { x.SessionId, x.Sequence });
                table.CheckConstraint("CK_copilot_session_events_Sequence", " \"Sequence\" > 0 ");
                table.ForeignKey(
                    name: "FK_copilot_session_events_copilot_sessions_OwnerId_SessionId",
                    columns: x => new { x.OwnerId, x.SessionId },
                    principalTable: "copilot_sessions",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_account_connections_OwnerId_IsSelected",
            table: "account_connections",
            columns: new[] { "OwnerId", "IsSelected" },
            unique: true,
            filter: "\"IsSelected\" = true");

        migrationBuilder.CreateIndex(
            name: "IX_app_users_Issuer_Subject",
            table: "app_users",
            columns: new[] { "Issuer", "Subject" },
            unique: true);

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
            name: "IX_connected_accounts_OwnerId_ConnectionId",
            table: "connected_accounts",
            columns: new[] { "OwnerId", "ConnectionId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_copilot_session_events_OwnerId_SessionId",
            table: "copilot_session_events",
            columns: new[] { "OwnerId", "SessionId" });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_EndedAtUtc",
            table: "copilot_sessions",
            column: "EndedAtUtc",
            filter: " \"EndedAtUtc\" IS NOT NULL ");

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_JobId_Attempt",
            table: "copilot_sessions",
            columns: new[] { "JobId", "Attempt" });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_OwnerId_JobId",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "JobId" });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_OwnerId_StartedAtUtc",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "StartedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_MailboxAlias_ConversationId",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "MailboxAlias", "ConversationId" });

        migrationBuilder.CreateIndex(
            name: "IX_inbox_messages_OwnerId_ReceivedAtUtc",
            table: "inbox_messages",
            columns: new[] { "OwnerId", "ReceivedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_job_request_aliases_JobId",
            table: "job_request_aliases",
            column: "JobId");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_CompletedAt",
            table: "jobs",
            column: "CompletedAt",
            filter: " \"CompletedAt\" IS NOT NULL ");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_LeaseUntil",
            table: "jobs",
            column: "LeaseUntil",
            filter: " \"Status\" = 'Running' ");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_ConnectionAlias",
            table: "jobs",
            columns: new[] { "OwnerId", "ConnectionAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_IdempotencyKey",
            table: "jobs",
            columns: new[] { "OwnerId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_Lane_Sequence",
            table: "jobs",
            columns: new[] { "OwnerId", "Lane", "Sequence" },
            filter: " \"Status\" IN ('Queued', 'Running') ");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_UpdatedAt",
            table: "jobs",
            columns: new[] { "OwnerId", "UpdatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_Sequence",
            table: "jobs",
            column: "Sequence",
            filter: " \"Status\" IN ('Queued', 'Running') ");

        migrationBuilder.CreateIndex(
            name: "IX_message_action_items_OwnerId_ThreadKey",
            table: "message_action_items",
            columns: new[] { "OwnerId", "ThreadKey" });

        migrationBuilder.CreateIndex(
            name: "IX_message_digest_threads_OwnerId_ConnectionAlias",
            table: "message_digest_threads",
            columns: new[] { "OwnerId", "ConnectionAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_news_entries_OwnerId_FirstSeenAtUtc",
            table: "news_entries",
            columns: new[] { "OwnerId", "FirstSeenAtUtc" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_news_entries_OwnerId_FirstSeenAtUtc_SubscriptionId_Key",
            table: "news_entries",
            columns: new[] { "OwnerId", "FirstSeenAtUtc", "SubscriptionId", "Key" },
            descending: new[] { false, true, false, false },
            filter: "\"ArticleText\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_news_entries_OwnerId_SubscriptionId_FirstSeenAtUtc_Key",
            table: "news_entries",
            columns: new[] { "OwnerId", "SubscriptionId", "FirstSeenAtUtc", "Key" },
            filter: "\"ArticleStatus\" IS NULL OR \"ArticleRetryAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_news_opml_lists_OwnerId_Url",
            table: "news_opml_lists",
            columns: new[] { "OwnerId", "Url" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_news_publishers_OwnerId_Origin",
            table: "news_publishers",
            columns: new[] { "OwnerId", "Origin" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_news_subscriptions_OwnerId_FeedUrl",
            table: "news_subscriptions",
            columns: new[] { "OwnerId", "FeedUrl" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_news_subscriptions_OwnerId_OpmlListId",
            table: "news_subscriptions",
            columns: new[] { "OwnerId", "OpmlListId" });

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

        migrationBuilder.Sql(MessageEmbeddingIndexes.CreateHnsw1536);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "app_users");

        migrationBuilder.DropTable(
            name: "cleanup_instructions");

        migrationBuilder.DropTable(
            name: "cleanup_plan_items");

        migrationBuilder.DropTable(
            name: "connected_accounts");

        migrationBuilder.DropTable(
            name: "connection_cache_generations");

        migrationBuilder.DropTable(
            name: "copilot_session_events");

        migrationBuilder.DropTable(
            name: "data_protection_keys");

        migrationBuilder.DropTable(
            name: "inbox_keep_vectors");

        migrationBuilder.DropTable(
            name: "inbox_sync_states");

        migrationBuilder.DropTable(
            name: "inbox_triage_states");

        migrationBuilder.DropTable(
            name: "job_request_aliases");

        migrationBuilder.DropTable(
            name: "message_action_item_states");

        migrationBuilder.DropTable(
            name: "message_action_items");

        migrationBuilder.DropTable(
            name: "message_digests");

        migrationBuilder.DropTable(
            name: "message_embeddings");

        migrationBuilder.DropTable(
            name: "news_credentials");

        migrationBuilder.DropTable(
            name: "news_entries");

        migrationBuilder.DropTable(
            name: "news_preferences");

        migrationBuilder.DropTable(
            name: "news_publisher_sessions");

        migrationBuilder.DropTable(
            name: "news_publishers");

        migrationBuilder.DropTable(
            name: "prepared_mailbox_operations");

        migrationBuilder.DropTable(
            name: "cleanup_plans");

        migrationBuilder.DropTable(
            name: "copilot_sessions");

        migrationBuilder.DropTable(
            name: "inbox_sender_preferences");

        migrationBuilder.DropTable(
            name: "message_digest_threads");

        migrationBuilder.DropTable(
            name: "inbox_messages");

        migrationBuilder.DropTable(
            name: "news_subscriptions");

        migrationBuilder.DropTable(
            name: "jobs");

        migrationBuilder.DropTable(
            name: "news_opml_lists");

        migrationBuilder.DropTable(
            name: "account_connections");

        migrationBuilder.DropTable(
            name: "owners");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
    }
}
