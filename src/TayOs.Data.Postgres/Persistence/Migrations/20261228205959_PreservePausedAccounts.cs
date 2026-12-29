using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261228205959_PreservePausedAccounts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "ResumeRequired",
            table: "account_connections",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.Sql("""
            UPDATE public.account_connections AS account
            SET "ResumeRequired" = TRUE
            WHERE account."Provider" <> 'personal'
                AND NOT EXISTS (
                    SELECT 1 FROM public.provider_opt_ins AS choice
                    WHERE choice."OwnerId" = account."OwnerId" AND choice."ProviderId" = account."Provider"
                );
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ResumeRequired",
            table: "account_connections");
    }
}
