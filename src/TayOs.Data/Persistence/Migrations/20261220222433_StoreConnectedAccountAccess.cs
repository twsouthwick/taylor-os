using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261220222433_StoreConnectedAccountAccess : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Access",
            table: "connected_accounts",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.Sql("""
            UPDATE connected_accounts
            SET "Access" = ("Capabilities" & 3) |
                CASE WHEN "Provider" = 'graph' AND ("Capabilities" & 2) <> 0 THEN 8 ELSE 0 END;

            -- The platform runs before plugin migrations. Only an existing mail module has legacy settings.
            DO $backfill$
            BEGIN
                IF to_regclass('mail.settings') IS NOT NULL THEN
                    UPDATE connected_accounts AS account
                    SET "Access" = account."Access" | 5
                    FROM mail.settings AS settings
                    WHERE account."OwnerId" = settings."OwnerId"
                      AND account."ConnectionId" = settings."ConnectionAlias"
                      AND settings."CleanupEnabled";
                END IF;
            END;
            $backfill$;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "Access",
            table: "connected_accounts");
    }
}
