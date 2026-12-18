using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261218203942_AddNewsOpmlLists : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "OpmlEntryUrl",
            table: "news_subscriptions",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true,
            collation: "C");

        migrationBuilder.AddColumn<Guid>(
            name: "OpmlListId",
            table: "news_subscriptions",
            type: "uuid",
            nullable: true);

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

        migrationBuilder.CreateIndex(
            name: "IX_news_subscriptions_OwnerId_OpmlListId",
            table: "news_subscriptions",
            columns: new[] { "OwnerId", "OpmlListId" });

        migrationBuilder.CreateIndex(
            name: "IX_news_opml_lists_OwnerId_Url",
            table: "news_opml_lists",
            columns: new[] { "OwnerId", "Url" },
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_news_subscriptions_news_opml_lists_OwnerId_OpmlListId",
            table: "news_subscriptions",
            columns: new[] { "OwnerId", "OpmlListId" },
            principalTable: "news_opml_lists",
            principalColumns: new[] { "OwnerId", "Id" },
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_news_subscriptions_news_opml_lists_OwnerId_OpmlListId",
            table: "news_subscriptions");

        migrationBuilder.DropTable(
            name: "news_opml_lists");

        migrationBuilder.DropIndex(
            name: "IX_news_subscriptions_OwnerId_OpmlListId",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "OpmlEntryUrl",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "OpmlListId",
            table: "news_subscriptions");
    }
}
