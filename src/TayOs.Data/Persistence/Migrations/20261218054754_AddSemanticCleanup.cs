using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261218054754_AddSemanticCleanup : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SemanticModel",
            table: "cleanup_plans",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "SimilarityThreshold",
            table: "cleanup_plans",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "Declined",
            table: "cleanup_plan_items",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<double>(
            name: "Similarity",
            table: "cleanup_plan_items",
            type: "double precision",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "inbox_keep_vectors",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                SenderKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false),
                LearnedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_inbox_keep_vectors", x => new { x.OwnerId, x.MailboxAlias, x.SenderKey, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_inbox_keep_vectors_inbox_sender_preferences_OwnerId_Mailbox~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.SenderKey },
                    principalTable: "inbox_sender_preferences",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "SenderKey" },
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "inbox_keep_vectors");

        migrationBuilder.DropColumn(
            name: "SemanticModel",
            table: "cleanup_plans");

        migrationBuilder.DropColumn(
            name: "SimilarityThreshold",
            table: "cleanup_plans");

        migrationBuilder.DropColumn(
            name: "Declined",
            table: "cleanup_plan_items");

        migrationBuilder.DropColumn(
            name: "Similarity",
            table: "cleanup_plan_items");
    }
}
