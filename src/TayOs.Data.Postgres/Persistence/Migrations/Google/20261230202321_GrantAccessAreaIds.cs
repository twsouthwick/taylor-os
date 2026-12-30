using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Google;

/// <inheritdoc />
internal partial class _20261230202321_GrantAccessAreaIds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Up(migrationBuilder, "google");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Down(migrationBuilder, "google");
    }
}
