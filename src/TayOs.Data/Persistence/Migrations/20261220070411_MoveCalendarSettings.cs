using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220070411_MoveCalendarSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CalendarSyncedAt",
            table: "connected_accounts");

        migrationBuilder.DropColumn(
            name: "ExcludedCalendarIds",
            table: "connected_accounts");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CalendarSyncedAt",
            table: "connected_accounts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ExcludedCalendarIds",
            table: "connected_accounts",
            type: "jsonb",
            nullable: true);
    }
}
