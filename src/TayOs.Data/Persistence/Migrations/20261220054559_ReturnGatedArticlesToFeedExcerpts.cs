using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220054559_ReturnGatedArticlesToFeedExcerpts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // News no longer marks articles as needing sign-in. Articles left that way by expired or revoked article
        // credentials return to the feed excerpt. 2 is FeedExcerptOnly, 3 the removed SignInRequired and 4 Unavailable.
        migrationBuilder.Sql("""
            UPDATE news_entries SET
                "ArticleStatus" = CASE WHEN "Excerpt" IS NULL THEN 4 ELSE 2 END,
                "ArticleReason" = CASE "ArticleReason"
                    WHEN 'Sign-in required. Reconnect this source to resume fetching.'
                        THEN 'The saved credentials for this source stopped working, so News shows the feed excerpt.'
                    WHEN 'Access revoked. Reconnect this source to resume fetching.'
                        THEN 'The saved credentials for this source were revoked, so News shows the feed excerpt.'
                    ELSE "ArticleReason" END,
                "ArticleText" = NULL, "ArticleTitle" = NULL, "ArticleAuthor" = NULL, "ArticlePublishedAtUtc" = NULL,
                "ArticleRetryAtUtc" = NULL
            WHERE "ArticleStatus" = 3;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Data only: the excerpts stay, because the sign-in state they replaced can't be told apart afterwards.
    }
}
