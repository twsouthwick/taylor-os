using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217155454_AddMessageEmbeddings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:vector", ",,");

        migrationBuilder.CreateTable(
            name: "message_embeddings",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                MailboxAlias = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProviderMessageId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false, collation: "C"),
                Model = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                ContentVersion = table.Column<int>(type: "integer", nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_message_embeddings", x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId });
                table.ForeignKey(
                    name: "FK_message_embeddings_inbox_messages_OwnerId_MailboxAlias_Prov~",
                    columns: x => new { x.OwnerId, x.MailboxAlias, x.ProviderMessageId },
                    principalTable: "inbox_messages",
                    principalColumns: new[] { "OwnerId", "MailboxAlias", "ProviderMessageId" },
                    onDelete: ReferentialAction.Cascade);
            });

        // pgvector requires a fixed dimension for an ANN index. Other model dimensions remain
        // valid in the unbounded column and use exact search until an index for them is added.
        migrationBuilder.Sql("""
            CREATE INDEX "IX_message_embeddings_vector_1536_hnsw"
            ON message_embeddings USING hnsw (("Vector"::vector(1536)) vector_cosine_ops)
            WHERE "Dimensions" = 1536
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "message_embeddings");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
    }
}
