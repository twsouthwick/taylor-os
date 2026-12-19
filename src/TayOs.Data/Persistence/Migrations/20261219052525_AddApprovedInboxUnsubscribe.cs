using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261219052525_AddApprovedInboxUnsubscribe : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeEndpoint",
            table: "inbox_messages",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeFingerprint",
            table: "cleanup_plan_items",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeOutcome",
            table: "cleanup_plan_items",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "UnsubscribeSelected",
            table: "cleanup_plan_items",
            type: "boolean",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "UnsubscribeEndpoint",
            table: "inbox_messages");

        migrationBuilder.DropColumn(
            name: "UnsubscribeFingerprint",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "UnsubscribeOutcome",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "UnsubscribeSelected",
            table: "cleanup_plan_items");
    }
}
