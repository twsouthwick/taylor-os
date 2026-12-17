using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217173121_AddNewsSubscriptions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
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
                LastSuccessfulRefreshAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_subscriptions", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_news_subscriptions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_news_subscriptions_OwnerId_FeedUrl",
            table: "news_subscriptions",
            columns: new[] { "OwnerId", "FeedUrl" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "news_subscriptions");
    }
}
