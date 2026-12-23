using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Ai;

/// <inheritdoc />
internal partial class _20261223013519_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "ai");

        migrationBuilder.CreateTable(
            name: "copilot_sessions",
            schema: "ai",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Attempt = table.Column<int>(type: "integer", nullable: false),
                Agent = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                EndedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_copilot_sessions", x => x.Id);
                table.UniqueConstraint("AK_copilot_sessions_OwnerId_Id", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_copilot_sessions_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "copilot_session_events",
            schema: "ai",
            columns: table => new
            {
                SessionId = table.Column<Guid>(type: "uuid", nullable: false),
                Sequence = table.Column<long>(type: "bigint", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                TimestampUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Payload = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_copilot_session_events", x => new { x.SessionId, x.Sequence });
                table.CheckConstraint("CK_copilot_session_events_Sequence", " \"Sequence\" > 0 ");
                table.ForeignKey(
                    name: "FK_copilot_session_events_copilot_sessions_OwnerId_SessionId",
                    columns: x => new { x.OwnerId, x.SessionId },
                    principalSchema: "ai",
                    principalTable: "copilot_sessions",
                    principalColumns: new[] { "OwnerId", "Id" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_session_events_OwnerId_SessionId",
            schema: "ai",
            table: "copilot_session_events",
            columns: new[] { "OwnerId", "SessionId" });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_EndedAtUtc",
            schema: "ai",
            table: "copilot_sessions",
            column: "EndedAtUtc",
            filter: " \"EndedAtUtc\" IS NOT NULL ");

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_JobId_Attempt",
            schema: "ai",
            table: "copilot_sessions",
            columns: new[] { "JobId", "Attempt" });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_OwnerId_JobId",
            schema: "ai",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "JobId" });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_OwnerId_StartedAtUtc",
            schema: "ai",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "StartedAtUtc" });

        // Jobs owns the principal table, outside this context's model.
        migrationBuilder.AddForeignKey(
            name: "FK_copilot_sessions_jobs_OwnerId_JobId",
            schema: "ai",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "JobId" },
            principalSchema: "jobs",
            principalTable: "jobs",
            principalColumns: new[] { "OwnerId", "Id" },
            onDelete: ReferentialAction.Cascade);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "copilot_session_events",
            schema: "ai");

        migrationBuilder.DropTable(
            name: "copilot_sessions",
            schema: "ai");
    }
}
