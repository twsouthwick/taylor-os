using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations;

/// <inheritdoc />
internal partial class _20261230184439_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "data_protection_keys",
            columns: table => new
            {
                FriendlyName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Xml = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_data_protection_keys", x => x.FriendlyName);
            });

        migrationBuilder.CreateTable(
            name: "owners",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_owners", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "account_connections",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Alias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DisplayName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastUsedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_account_connections", x => new { x.OwnerId, x.Alias });
                table.ForeignKey(
                    name: "FK_account_connections_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "app_users",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false, collation: "C"),
                Email = table.Column<string>(type: "character varying(320)", maxLength: 320, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_app_users", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_app_users_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "connection_cache_generations",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ConnectionId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                Generation = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_connection_cache_generations", x => new { x.OwnerId, x.ConnectionId });
                table.ForeignKey(
                    name: "FK_connection_cache_generations_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "custom_page_seeds",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_custom_page_seeds", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_custom_page_seeds_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "custom_pages",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                Id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                IconId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                LayoutStyleId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Order = table.Column<int>(type: "integer", nullable: false),
                IsHidden = table.Column<bool>(type: "boolean", nullable: false),
                TemplateId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_custom_pages", x => new { x.OwnerId, x.Id });
                table.ForeignKey(
                    name: "FK_custom_pages_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "dashboard_preferences",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                DesignStyle = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true, collation: "C"),
                Theme = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true, collation: "C"),
                DisplayTimeZone = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_dashboard_preferences", x => x.OwnerId);
                table.ForeignKey(
                    name: "FK_dashboard_preferences_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "page_layouts",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                PageId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Layout = table.Column<string>(type: "jsonb", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_page_layouts", x => new { x.OwnerId, x.PageId });
                table.ForeignKey(
                    name: "FK_page_layouts_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "provider_opt_ins",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                ProviderId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C"),
                Enabled = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_provider_opt_ins", x => new { x.OwnerId, x.ProviderId });
                table.ForeignKey(
                    name: "FK_provider_opt_ins_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_app_users_Issuer_Subject",
            table: "app_users",
            columns: new[] { "Issuer", "Subject" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "account_connections");

        migrationBuilder.DropTable(
            name: "app_users");

        migrationBuilder.DropTable(
            name: "connection_cache_generations");

        migrationBuilder.DropTable(
            name: "custom_page_seeds");

        migrationBuilder.DropTable(
            name: "custom_pages");

        migrationBuilder.DropTable(
            name: "dashboard_preferences");

        migrationBuilder.DropTable(
            name: "data_protection_keys");

        migrationBuilder.DropTable(
            name: "page_layouts");

        migrationBuilder.DropTable(
            name: "provider_opt_ins");

        migrationBuilder.DropTable(
            name: "owners");
    }
}
