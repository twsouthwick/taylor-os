using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261222200343_MoveJobsToModule : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DELETE FROM copilot_sessions");

        migrationBuilder.DropForeignKey(
            name: "FK_copilot_sessions_jobs_OwnerId_JobId",
            table: "copilot_sessions");

        migrationBuilder.DropTable(
            name: "job_request_aliases");

        migrationBuilder.DropTable(
            name: "jobs");

        migrationBuilder.DropIndex(
            name: "IX_copilot_sessions_OwnerId_JobId",
            table: "copilot_sessions");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "jobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Attempts = table.Column<int>(type: "integer", nullable: false),
                AvailableAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CancelRequested = table.Column<bool>(type: "boolean", nullable: false),
                Checkpoint = table.Column<int>(type: "integer", nullable: false),
                CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                ConnectionAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Error = table.Column<string>(type: "text", nullable: true),
                ExecutionId = table.Column<Guid>(type: "uuid", nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Lane = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Message = table.Column<string>(type: "text", nullable: false),
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Payload = table.Column<string>(type: "jsonb", nullable: false),
                Progress = table.Column<int>(type: "integer", nullable: false),
                ProtectedInput = table.Column<string>(type: "text", nullable: true),
                ReplaySafe = table.Column<bool>(type: "boolean", nullable: false),
                Result = table.Column<string>(type: "jsonb", nullable: true),
                Sequence = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_jobs", x => x.Id);
                table.UniqueConstraint("AK_jobs_OwnerId_Id", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_jobs_account_connections_OwnerId_ConnectionAlias",
                    columns: x => new { x.OwnerId, x.ConnectionAlias },
                    principalTable: "account_connections",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_jobs_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "job_request_aliases",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_job_request_aliases", x => new { x.OwnerId, x.IdempotencyKey });
                table.ForeignKey(
                    name: "FK_job_request_aliases_jobs_JobId",
                    column: x => x.JobId,
                    principalTable: "jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_job_request_aliases_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_copilot_sessions_OwnerId_JobId",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "JobId" });

        migrationBuilder.CreateIndex(
            name: "IX_job_request_aliases_JobId",
            table: "job_request_aliases",
            column: "JobId");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_CompletedAt",
            table: "jobs",
            column: "CompletedAt",
            filter: " \"CompletedAt\" IS NOT NULL ");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_LeaseUntil",
            table: "jobs",
            column: "LeaseUntil",
            filter: " \"Status\" = 'Running' ");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_ConnectionAlias",
            table: "jobs",
            columns: new[] { "OwnerId", "ConnectionAlias" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_IdempotencyKey",
            table: "jobs",
            columns: new[] { "OwnerId", "IdempotencyKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_Lane_Sequence",
            table: "jobs",
            columns: new[] { "OwnerId", "Lane", "Sequence" },
            filter: " \"Status\" IN ('Queued', 'Running') ");

        migrationBuilder.CreateIndex(
            name: "IX_jobs_OwnerId_UpdatedAt",
            table: "jobs",
            columns: new[] { "OwnerId", "UpdatedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_jobs_Sequence",
            table: "jobs",
            column: "Sequence",
            filter: " \"Status\" IN ('Queued', 'Running') ");

        migrationBuilder.AddForeignKey(
            name: "FK_copilot_sessions_jobs_OwnerId_JobId",
            table: "copilot_sessions",
            columns: new[] { "OwnerId", "JobId" },
            principalTable: "jobs",
            principalColumns: new[] { "OwnerId", "Id" },
            onDelete: ReferentialAction.Cascade);
    }
}
