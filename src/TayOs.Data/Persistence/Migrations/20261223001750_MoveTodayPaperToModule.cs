using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261223001750_MoveTodayPaperToModule : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "today_paper_schedules");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "today_paper_schedules",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                LastEditionDate = table.Column<DateOnly>(type: "date", nullable: true),
                LocalTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                NextDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                TimeZoneId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_today_paper_schedules", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_today_paper_schedules_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_today_paper_schedules_Enabled_NextDueUtc",
            table: "today_paper_schedules",
            columns: new[] { "Enabled", "NextDueUtc" });
    }
}
