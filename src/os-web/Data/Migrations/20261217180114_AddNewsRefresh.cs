using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217180114_AddNewsRefresh : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DocumentHash",
            table: "news_subscriptions",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ETag",
            table: "news_subscriptions",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "LastModified",
            table: "news_subscriptions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "LastRefreshChangedEntries",
            table: "news_subscriptions",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<Guid>(
            name: "LastRefreshExecutionId",
            table: "news_subscriptions",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "LastRefreshJobId",
            table: "news_subscriptions",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RefreshError",
            table: "news_subscriptions",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "RefreshErrorIsTransient",
            table: "news_subscriptions",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "ValidatorUrl",
            table: "news_subscriptions",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "job_request_aliases",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                IdempotencyKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_job_request_aliases", x => new { x.OwnerId, x.IdempotencyKey });
                table.ForeignKey(
                    name: "FK_job_request_aliases_jobs_JobId",
                    column: x => x.JobId,
                    principalTable: "jobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_job_request_aliases_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "news_entries",
            columns: table => new
            {
                OwnerId = table.Column<Guid>(type: "uuid", nullable: false),
                SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                Key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                FeedTitle = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Title = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                Excerpt = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                PublishedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FirstSeenAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_news_entries", x => new { x.OwnerId, x.SubscriptionId, x.Key });
                table.ForeignKey(
                    name: "FK_news_entries_owners_OwnerId",
                    column: x => x.OwnerId,
                    principalTable: "owners",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_job_request_aliases_JobId",
            table: "job_request_aliases",
            column: "JobId");

        migrationBuilder.CreateIndex(
            name: "IX_news_entries_OwnerId_FirstSeenAtUtc",
            table: "news_entries",
            columns: new[] { "OwnerId", "FirstSeenAtUtc" },
            descending: new[] { false, true });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "job_request_aliases");

        migrationBuilder.DropTable(
            name: "news_entries");

        migrationBuilder.DropColumn(
            name: "DocumentHash",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "ETag",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "LastModified",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "LastRefreshChangedEntries",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "LastRefreshExecutionId",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "LastRefreshJobId",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "RefreshError",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "RefreshErrorIsTransient",
            table: "news_subscriptions");

        migrationBuilder.DropColumn(
            name: "ValidatorUrl",
            table: "news_subscriptions");
    }
}
