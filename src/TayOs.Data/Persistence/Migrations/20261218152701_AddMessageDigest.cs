using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261218152701_AddMessageDigest : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "message_digest_threads",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ThreadKey = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false, collation: "C"),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Subject = table.Column<string>(type: "text", nullable: false),
                Summary = table.Column<string>(type: "text", nullable: false),
                NeedsYou = table.Column<bool>(type: "boolean", nullable: false),
                LatestActivityUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                SummarizedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_digest_threads", x => new { x.OwnerId, x.ThreadKey });
                table.ForeignKey(
                    name: "FK_message_digest_threads_mailbox_accounts_OwnerId_ConnectionA~",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "message_digests",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                PromptVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                GeneratedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Topics = table.Column<string>(type: "text", nullable: false),
                OmittedThreads = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_digests", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_message_digests_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_message_digest_threads_OwnerId_ConnectionAlias",
            table: "message_digest_threads",
            columns: new[] { "OwnerId", "ConnectionAlias" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "message_digest_threads");

        migrationBuilder.DropTable(
            name: "message_digests");
    }
}
