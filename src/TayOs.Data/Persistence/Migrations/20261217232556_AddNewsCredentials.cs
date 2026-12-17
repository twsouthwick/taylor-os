using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217232556_AddNewsCredentials : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "CredentialRevision",
            table: "news_subscriptions",
            type: "uuid",
            nullable: false,
            defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

        migrationBuilder.AddColumn<bool>(
            name: "FeedSignInRequired",
            table: "news_subscriptions",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "ArticleCredentialOrigin",
            table: "news_entries",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true,
            collation: "C");

        migrationBuilder.AddColumn<bool>(
            name: "FromPrivateFeed",
            table: "news_entries",
            type: "boolean",
            nullable: false,
            defaultValue: false);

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
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "news_credentials");

        migrationBuilder.DropColumn(
            name: "CredentialRevision",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "FeedSignInRequired",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "ArticleCredentialOrigin",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "FromPrivateFeed",
            table: "news_entries");
    }
}
