using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Rss.Migrations;

/// <inheritdoc />
internal partial class _20261220010653_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "rss");

        migrationBuilder.CreateTable(
            name: "rss_feed_state",
            schema: "rss",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: true),
                OpmlListId = table.Column<Guid>(type: "uuid", nullable: true),
                ETag = table.Column<string>(type: "text", nullable: true),
                LastModified = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ValidatorUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false),
                DocumentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                CredentialRevision = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_rss_feed_state", x => x.Id);
                table.CheckConstraint("ck_rss_feed_state_one_source", "(\"SubscriptionId\" IS NULL) <> (\"OpmlListId\" IS NULL)");
                table.ForeignKey(
                    name: "FK_rss_feed_state_news_opml_lists_OwnerId_OpmlListId",
                    columns: x => new { x.OwnerId, x.OpmlListId },
                    principalTable: "news_opml_lists",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_rss_feed_state_news_subscriptions_OwnerId_SubscriptionId",
                    columns: x => new { x.OwnerId, x.SubscriptionId },
                    principalTable: "news_subscriptions",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_rss_feed_state_OwnerId_OpmlListId",
            schema: "rss",
            table: "rss_feed_state",
            columns: new[] { "OwnerId", "OpmlListId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_rss_feed_state_OwnerId_SubscriptionId",
            schema: "rss",
            table: "rss_feed_state",
            columns: new[] { "OwnerId", "SubscriptionId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "rss_feed_state",
            schema: "rss");
    }
}
