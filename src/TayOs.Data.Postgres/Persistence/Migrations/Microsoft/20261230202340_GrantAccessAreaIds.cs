using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Microsoft;

/// <inheritdoc />
internal partial class _20261230202340_GrantAccessAreaIds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Up(migrationBuilder, "microsoft");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Down(migrationBuilder, "microsoft");
    }
}
