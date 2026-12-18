using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261218180258_AddMessageActionItems : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "message_action_item_states",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                MissingSinceUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_action_item_states", x => new { x.OwnerId, x.ItemKey });
                table.ForeignKey(
                    name: "FK_message_action_item_states_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_action_items",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ItemKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                ThreadKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                Action = table.Column<string>(type: "text", nullable: false),
                AskedOf = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                Ordinal = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_action_items", x => new { x.OwnerId, x.ItemKey });
                table.ForeignKey(
                    name: "FK_message_action_items_message_digest_threads_OwnerId_ThreadK~",
                    columns: x => new { x.OwnerId, x.ThreadKey },
                    principalTable: "message_digest_threads",
                    principalColumns: new[] { "OwnerId", "ThreadKey" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_message_action_items_OwnerId_ThreadKey",
            table: "message_action_items",
            columns: new[] { "OwnerId", "ThreadKey" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "message_action_item_states");

        migrationBuilder.DropTable(
            name: "message_action_items");
    }
}
