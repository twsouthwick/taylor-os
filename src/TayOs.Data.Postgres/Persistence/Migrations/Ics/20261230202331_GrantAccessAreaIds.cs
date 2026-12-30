using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Ics;

/// <inheritdoc />
internal partial class _20261230202331_GrantAccessAreaIds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Up(migrationBuilder, "ics");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Down(migrationBuilder, "ics");
    }
}
