using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217182717_AddOutlookCalendarSnapshots : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CalendarSnapshot",
            table: "connected_accounts",
            type: "jsonb",
            nullable: true);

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

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CalendarSnapshot",
            table: "connected_accounts");

        migrationBuilder.DropColumn(
            name: "CalendarSyncedAt",
            table: "connected_accounts");

        migrationBuilder.DropColumn(
            name: "ExcludedCalendarIds",
            table: "connected_accounts");
    }
}
