using Microsoft.EntityFrameworkCore.Migrations;

namespace TayOs.Data.Postgres.Persistence.Migrations;

// This mapping belongs to the old schema and must not change with current access registrations.
internal static class LegacyGrantAccess
{
    internal static void Up(MigrationBuilder migration, string schema) => migration.Sql($"""
        ALTER TABLE "{schema}".accounts ALTER COLUMN "Access" TYPE text[] USING
            array_remove(ARRAY[
                CASE WHEN ("Access" & 1) <> 0 THEN 'mail.read' END,
                CASE WHEN ("Access" & 2) <> 0 THEN 'calendar.read' END,
                CASE WHEN ("Access" & 4) <> 0 THEN 'mail.write' END,
                CASE WHEN ("Access" & 8) <> 0 THEN 'calendar.write' END,
                CASE WHEN ("Access" & 16) <> 0 THEN 'tasks.read' END,
                CASE WHEN ("Access" & 32) <> 0 THEN 'tasks.write' END
            ], NULL);
        """);

    internal static void Down(MigrationBuilder migration, string schema) => migration.Sql($"""
        ALTER TABLE "{schema}".accounts ALTER COLUMN "Access" TYPE integer USING (
            CASE WHEN 'mail.read' = ANY("Access") THEN 1 ELSE 0 END +
            CASE WHEN 'calendar.read' = ANY("Access") THEN 2 ELSE 0 END +
            CASE WHEN 'mail.write' = ANY("Access") THEN 4 ELSE 0 END +
            CASE WHEN 'calendar.write' = ANY("Access") THEN 8 ELSE 0 END +
            CASE WHEN 'tasks.read' = ANY("Access") THEN 16 ELSE 0 END +
            CASE WHEN 'tasks.write' = ANY("Access") THEN 32 ELSE 0 END
        );
        """);
}
