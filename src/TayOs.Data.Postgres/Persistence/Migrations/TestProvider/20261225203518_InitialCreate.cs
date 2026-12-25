using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Postgres.Persistence.Migrations.TestProvider;

/// <inheritdoc />
internal partial class _20261225203518_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(
            name: "test_provider");

        migrationBuilder.CreateTable(
            name: "feature_choices",
            schema: "test_provider",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                FeatureId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false, collation: "C")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_feature_choices", x => new { x.OwnerId, x.FeatureId });
                table.ForeignKey(
                    name: "FK_feature_choices_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "feature_choices",
            schema: "test_provider");
    }
}
