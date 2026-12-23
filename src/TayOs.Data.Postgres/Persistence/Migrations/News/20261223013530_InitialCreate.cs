using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.News;

/// <inheritdoc />
internal partial class _20261223013530_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "news");

        migrationBuilder.CreateTable(
            name: "entries",
            schema: "news",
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
                FromPrivateFeed = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_entries", x => new { x.OwnerId, x.SubscriptionId, x.Key });
                table.ForeignKey(
                    name: "FK_entries_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "opml_lists",
            schema: "news",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                LastSuccessfulSyncAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                SyncError = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_opml_lists", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_opml_lists_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "preferences",
            schema: "news",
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
                table.PrimaryKey("PK_preferences", x => new { x.OwnerId, x.Kind, x.Value });
                table.ForeignKey(
                    name: "FK_preferences_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "publishers",
            schema: "news",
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
                table.PrimaryKey("PK_publishers", x => new { x.OwnerId, x.PublisherId });
                table.ForeignKey(
                    name: "FK_publishers_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "subscriptions",
            schema: "news",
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
                LastRefreshExecutionId = table.Column<Guid>(type: "uuid", nullable: true),
                LastRefreshJobId = table.Column<Guid>(type: "uuid", nullable: true),
                LastRefreshChangedEntries = table.Column<int>(type: "integer", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                OpmlListId = table.Column<Guid>(type: "uuid", nullable: true),
                OpmlEntryUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_subscriptions", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_subscriptions_opml_lists_OwnerId_OpmlListId",
                    columns: x => new { x.OwnerId, x.OpmlListId },
                    principalSchema: "news",
                    principalTable: "opml_lists",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_subscriptions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "credentials",
            schema: "news",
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
                table.PrimaryKey("PK_credentials", x => new { x.OwnerId, x.SubscriptionId, x.Use });
                table.ForeignKey(
                    name: "FK_credentials_subscriptions_OwnerId_SubscriptionId",
                    columns: x => new { x.OwnerId, x.SubscriptionId },
                    principalSchema: "news",
                    principalTable: "subscriptions",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_entries_OwnerId_FirstSeenAtUtc",
            schema: "news",
            table: "entries",
            columns: new[] { "OwnerId", "FirstSeenAtUtc" },
            descending: new[] { false, true });

        migrationBuilder.CreateIndex(
            name: "IX_entries_OwnerId_FirstSeenAtUtc_SubscriptionId_Key",
            schema: "news",
            table: "entries",
            columns: new[] { "OwnerId", "FirstSeenAtUtc", "SubscriptionId", "Key" },
            descending: new[] { false, true, false, false },
            filter: "\"ArticleText\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_entries_OwnerId_SubscriptionId_FirstSeenAtUtc_Key",
            schema: "news",
            table: "entries",
            columns: new[] { "OwnerId", "SubscriptionId", "FirstSeenAtUtc", "Key" },
            filter: "\"ArticleStatus\" IS NULL OR \"ArticleRetryAtUtc\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_opml_lists_OwnerId_Url",
            schema: "news",
            table: "opml_lists",
            columns: new[] { "OwnerId", "Url" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_publishers_OwnerId_Origin",
            schema: "news",
            table: "publishers",
            columns: new[] { "OwnerId", "Origin" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_subscriptions_OwnerId_FeedUrl",
            schema: "news",
            table: "subscriptions",
            columns: new[] { "OwnerId", "FeedUrl" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_subscriptions_OwnerId_OpmlListId",
            schema: "news",
            table: "subscriptions",
            columns: new[] { "OwnerId", "OpmlListId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "credentials",
            schema: "news");

        migrationBuilder.DropTable(
            name: "entries",
            schema: "news");

        migrationBuilder.DropTable(
            name: "preferences",
            schema: "news");

        migrationBuilder.DropTable(
            name: "publishers",
            schema: "news");

        migrationBuilder.DropTable(
            name: "subscriptions",
            schema: "news");

        migrationBuilder.DropTable(
            name: "opml_lists",
            schema: "news");
    }
}
