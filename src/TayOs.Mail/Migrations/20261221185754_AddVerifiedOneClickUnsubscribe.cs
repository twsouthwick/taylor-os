using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Mail.Migrations;

/// <inheritdoc />
internal partial class _20261221185754_AddVerifiedOneClickUnsubscribe : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeDomain",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "character varying(253)",
            maxLength: 253,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeEndpointProtected",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeOutcome",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "UnsubscribeSelected",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "UnsubscribeStatus",
            schema: "mail",
            table: "cleanup_plan_items",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "UnsubscribeDomain",
            schema: "mail",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "UnsubscribeEndpointProtected",
            schema: "mail",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "UnsubscribeOutcome",
            schema: "mail",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "UnsubscribeSelected",
            schema: "mail",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "UnsubscribeStatus",
            schema: "mail",
            table: "cleanup_plan_items");
    }
}
