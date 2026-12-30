using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.CalDav;

/// <inheritdoc />
internal partial class _20261230202311_GrantAccessAreaIds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Up(migrationBuilder, "caldav");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        LegacyGrantAccess.Down(migrationBuilder, "caldav");
    }
}
