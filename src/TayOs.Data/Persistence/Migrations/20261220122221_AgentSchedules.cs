using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220122221_AgentSchedules : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "agent_schedules",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Revision = table.Column<int>(type: "integer", nullable: false),
                AgentId = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                AgentVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                CronExpression = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                TimeZoneId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                ProtectedConfiguration = table.Column<string>(type: "text", nullable: false),
                NextDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastDispatchedDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastJobId = table.Column<Guid>(type: "uuid", nullable: true),
                LastErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                LastError = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_agent_schedules", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_agent_schedules_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_agent_schedules_Enabled_NextDueUtc",
            table: "agent_schedules",
            columns: new[] { "Enabled", "NextDueUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_agent_schedules_Id",
            table: "agent_schedules",
            column: "Id",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_agent_schedules_OwnerId_AgentId",
            table: "agent_schedules",
            columns: new[] { "OwnerId", "AgentId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "agent_schedules");
    }
}
