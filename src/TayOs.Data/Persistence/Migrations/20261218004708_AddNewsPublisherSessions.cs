using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261218004708_AddNewsPublisherSessions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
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
                Origin = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: false, collation: "C"),
                Status = table.Column<int>(type: "integer", nullable: false),
                ProtectedState = table.Column<byte[]>(type: "bytea", nullable: true),
                Revision = table.Column<Guid>(type: "uuid", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                AllowRemoteArticleText = table.Column<bool>(type: "boolean", nullable: false)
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

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "news_publisher_sessions");

        migrationBuilder.DropColumn(
            name: "ArticlePublisherId",
            table: "news_entries");
    }
}
