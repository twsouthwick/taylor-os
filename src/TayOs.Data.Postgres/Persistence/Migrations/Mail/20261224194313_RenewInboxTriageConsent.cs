using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.Mail;

/// <inheritdoc />
internal partial class _20261224194313_RenewInboxTriageConsent : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ConsentVersion",
            schema: "mail",
            table: "inbox_triage_states",
            type: "integer",
            nullable: true);

        // Invalidate the old generation even for workers that only check the consent ID.
        migrationBuilder.Sql("""
            UPDATE mail.inbox_triage_states
            SET "ConsentVersion" = 1, "ConsentId" = NULL
            WHERE "ConsentId" IS NOT NULL
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ConsentVersion",
            schema: "mail",
            table: "inbox_triage_states");
    }
}
