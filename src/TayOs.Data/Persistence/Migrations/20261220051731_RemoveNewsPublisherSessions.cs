using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220051731_RemoveNewsPublisherSessions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Publisher sign-in is removed, so articles read with a publisher session, or gated without credentials, return to
        // the feed excerpt. 2 is FeedExcerptOnly, 3 SignInRequired and 4 Unavailable.
        migrationBuilder.Sql("""
            UPDATE news_entries SET
                "ArticleStatus" = CASE WHEN "Excerpt" IS NULL THEN 4 ELSE 2 END,
                "ArticleReason" = CASE WHEN "ArticlePublisherId" IS NULL THEN "ArticleReason"
                    ELSE 'Publisher sign-in was removed. Showing the feed excerpt.' END,
                "ArticleText" = NULL, "ArticleTitle" = NULL, "ArticleAuthor" = NULL, "ArticlePublishedAtUtc" = NULL,
                "ArticleRetryAtUtc" = NULL, "ArticleCredentialOrigin" = NULL
            WHERE "ArticlePublisherId" IS NOT NULL
                OR ("ArticleStatus" = 3 AND "ArticleCredentialOrigin" IS NULL
                    AND "ArticleReason" = 'The publisher requires sign-in or a subscription.');
            """);

        migrationBuilder.DropTable(
            name: "news_publisher_sessions");

        migrationBuilder.DropColumn(
            name: "ArticlePublisherId",
            table: "news_entries");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ArticlePublisherId",
            table: "news_entries",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true,
            collation: "C");

        migrationBuilder.CreateTable(
            name: "news_publisher_sessions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PublisherId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                AllowRemoteArticleText = table.Column<bool>(type: "boolean", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                ProtectedState = table.Column<byte[]>(type: "bytea", nullable: true),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                Status = table.Column<int>(type: "integer", nullable: false)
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
    }
}
