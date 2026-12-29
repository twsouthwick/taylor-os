using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.News;

/// <inheritdoc />
internal partial class _20261228210018_PreservePausedNewsSetup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            schema: "news",
            table: "opml_lists",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE news.opml_lists AS list
            SET "ResumeRequired" = TRUE
            WHERE NOT EXISTS (
                SELECT 1 FROM public.provider_opt_ins AS choice
                WHERE choice."OwnerId" = list."OwnerId" AND choice."ProviderId" = 'rss'
            );

            UPDATE news.subscriptions AS feed
            SET "IsPaused" = TRUE
            WHERE feed."OpmlListId" IS NULL AND feed."FeedUrl" NOT LIKE 'local-feed:%'
                AND NOT EXISTS (
                    SELECT 1 FROM public.provider_opt_ins AS choice
                    WHERE choice."OwnerId" = feed."OwnerId" AND choice."ProviderId" = 'rss'
                );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            schema: "news",
            table: "opml_lists");
    }
}
