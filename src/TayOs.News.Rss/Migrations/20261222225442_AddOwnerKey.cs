using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.News.Rss.Migrations;

/// <inheritdoc />
internal partial class _20261222225442_AddOwnerKey : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The platform's MoveNewsToModule already dropped the keys to its news tables, and their sources with them.
        migrationBuilder.Sql("DELETE FROM rss.rss_feed_state;");

        migrationBuilder.AddForeignKey(
            name: "FK_rss_feed_state_owners_OwnerId",
            schema: "rss",
            table: "rss_feed_state",
            column: "OwnerId",
            principalTable: "owners",
            principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_rss_feed_state_owners_OwnerId",
            schema: "rss",
            table: "rss_feed_state");
    }
}
