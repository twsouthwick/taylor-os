using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace TayOs.Data.Migrations;

[DbContext(typeof(TayOsDbContext))]
[Migration("20261216150000_InitialOwnerScopedPersistence")]
public sealed class InitialOwnerScopedPersistence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "data_protection_keys",
            columns: table => new
            {
                FriendlyName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Xml = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_data_protection_keys", key => key.FriendlyName));

        migrationBuilder.CreateTable(
            name: "owners",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_owners", owner => owner.Id));

        migrationBuilder.CreateTable(
            name: "mailbox_accounts",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                IsSelected = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_mailbox_accounts", account => new { account.OwnerId, account.Alias });
                table.ForeignKey(
                    name: "FK_mailbox_accounts_owners_OwnerId",
                    column: account => account.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "prepared_mailbox_operations",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                OperationId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Folder = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                MessageIds = table.Column<string>(type: "text", nullable: false),
                DestinationFolderId = table.Column<string>(type: "text", nullable: true),
                TargetFolderId = table.Column<string>(type: "text", nullable: true),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                Summary = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_prepared_mailbox_operations", operation => new { operation.OwnerId, operation.OperationId });
                table.ForeignKey(
                    name: "FK_prepared_mailbox_operations_mailbox_accounts",
                    columns: operation => new { operation.OwnerId, operation.MailboxAlias },
                    principalTable: "mailbox_accounts",
                    principalColumns: new[] { "OwnerId", "Alias" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_mailbox_accounts_OwnerId_IsSelected",
            table: "mailbox_accounts",
            columns: new[] { "OwnerId", "IsSelected" },
            unique: true,
            filter: "\"IsSelected\" = true");

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_OwnerId_ExpiresAtUtc",
            table: "prepared_mailbox_operations",
            columns: new[] { "OwnerId", "ExpiresAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_prepared_mailbox_operations_OwnerId_MailboxAlias",
            table: "prepared_mailbox_operations",
            columns: new[] { "OwnerId", "MailboxAlias" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "data_protection_keys");
        migrationBuilder.DropTable(name: "prepared_mailbox_operations");
        migrationBuilder.DropTable(name: "mailbox_accounts");
        migrationBuilder.DropTable(name: "owners");
    }
}
