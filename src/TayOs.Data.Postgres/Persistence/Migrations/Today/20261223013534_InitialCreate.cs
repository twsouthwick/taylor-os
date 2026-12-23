using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Today;

/// <inheritdoc />
internal partial class _20261223013534_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "today");

        migrationBuilder.CreateTable(
            name: "paper_schedules",
            schema: "today",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Enabled = table.Column<bool>(type: "boolean", nullable: false),
                LocalTime = table.Column<TimeOnly>(type: "time without time zone", nullable: false),
                TimeZoneId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                NextDueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastEditionDate = table.Column<DateOnly>(type: "date", nullable: true),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_paper_schedules", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_paper_schedules_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_paper_schedules_Enabled_NextDueUtc",
            schema: "today",
            table: "paper_schedules",
            columns: new[] { "Enabled", "NextDueUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "paper_schedules",
            schema: "today");
    }
}
