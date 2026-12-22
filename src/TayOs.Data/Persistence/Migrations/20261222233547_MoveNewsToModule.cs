using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222233547_MoveNewsToModule : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // News moves to TayOs.News without copying its data. The RSS provider's state referenced these tables
        // before its own migration replaces those keys, and the platform migrates first.
        migrationBuilder.Sql("""
            ALTER TABLE IF EXISTS rss.rss_feed_state DROP CONSTRAINT IF EXISTS "FK_rss_feed_state_news_opml_lists_OwnerId_OpmlListId";
            ALTER TABLE IF EXISTS rss.rss_feed_state DROP CONSTRAINT IF EXISTS "FK_rss_feed_state_news_subscriptions_OwnerId_SubscriptionId";
            """);

        migrationBuilder.DropTable(
            name: "news_credentials");

        migrationBuilder.DropTable(
            name: "news_entries");

        migrationBuilder.DropTable(
            name: "news_preferences");

        migrationBuilder.DropTable(
            name: "news_publishers");

        migrationBuilder.DropTable(
            name: "news_subscriptions");

        migrationBuilder.DropTable(
            name: "news_opml_lists");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "news_entries",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ArticleAuthor = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ArticleCredentialOrigin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true, collation: "C"),
                ArticlePublishedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ArticleReason = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ArticleRetryAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ArticleStatus = table.Column<int>(type: "integer", nullable: true),
                ArticleText = table.Column<string>(type: "character varying(32768)", maxLength: 32768, nullable: true),
                ArticleTitle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Excerpt = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                FeedTitle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                FromPrivateFeed = table.Column<bool>(type: "boolean", nullable: false),
                PublishedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true)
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
                LastSuccessfulSyncAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SyncError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C")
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
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Weight = table.Column<int>(type: "integer", nullable: false)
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
            name: "news_publishers",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PublisherId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                NavigationOrigins = table.Column<string[]>(type: "text[]", nullable: false),
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                SignInUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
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
            name: "news_subscriptions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CredentialRevision = table.Column<Guid>(type: "uuid", nullable: false),
                FeedSignInRequired = table.Column<bool>(type: "boolean", nullable: false),
                FeedUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Group = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                IsPaused = table.Column<bool>(type: "boolean", nullable: false),
                LastRefreshChangedEntries = table.Column<int>(type: "integer", nullable: false),
                LastRefreshExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                LastRefreshJobId = table.Column<Guid>(type: "uuid", nullable: true),
                LastSuccessfulRefreshAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                OpmlEntryUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true, collation: "C"),
                OpmlListId = table.Column<Guid>(type: "uuid", nullable: true),
                RefreshError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                RefreshErrorIsTransient = table.Column<bool>(type: "boolean", nullable: false),
                SiteUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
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
            name: "news_credentials",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                Use = table.Column<int>(type: "integer", nullable: false),
                AllowRemoteArticleText = table.Column<bool>(type: "boolean", nullable: false),
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                ProtectedCredential = table.Column<byte[]>(type: "bytea", nullable: true),
                Status = table.Column<int>(type: "integer", nullable: false)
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
    }
}
