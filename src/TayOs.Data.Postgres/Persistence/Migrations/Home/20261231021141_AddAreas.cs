using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Home;

/// <inheritdoc />
internal partial class _20261231021141_AddAreas : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Area",
            schema: "home",
            table: "entities",
            type: "character varying(60)",
            maxLength: 60,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "AreaCheckedAt",
            schema: "home",
            table: "entities",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Area",
            schema: "home",
            table: "entities");

        migrationBuilder.DropColumn(
            name: "AreaCheckedAt",
            schema: "home",
            table: "entities");
    }
}
