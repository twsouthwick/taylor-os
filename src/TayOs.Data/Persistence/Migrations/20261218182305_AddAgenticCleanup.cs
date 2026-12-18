using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261218182305_AddAgenticCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Source",
            table: "cleanup_plans",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "Suggestions");

        migrationBuilder.AddColumn<string>(
            name: "Reason",
            table: "cleanup_plan_items",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "cleanup_instructions",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cleanup_instructions", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_cleanup_instructions_mailbox_accounts_OwnerId_MailboxAlias",
                    columns: x => new { x.OwnerId, x.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_cleanup_instructions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_cleanup_instructions_OwnerId_MailboxAlias",
            table: "cleanup_instructions",
            columns: new[] { "OwnerId", "MailboxAlias" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "cleanup_instructions");

        migrationBuilder.DropColumn(
            name: "Source",
            table: "cleanup_plans");

        migrationBuilder.DropColumn(
            name: "Reason",
            table: "cleanup_plan_items");
    }
}
