using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261219052942_AddNewsPublishers : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "news_publishers",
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
                table.PrimaryKey("PK_news_publishers", x => new { x.OwnerId, x.PublisherId });
                table.ForeignKey(
                    name: "FK_news_publishers_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_news_publishers_OwnerId_Origin",
            table: "news_publishers",
            columns: new[] { "OwnerId", "Origin" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "news_publishers");
    }
}
