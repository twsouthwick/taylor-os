using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TayOs.Data.Migrations;

/// <inheritdoc />
public partial class _20261217181017_AddNewsArticles : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ArticleAuthor",
            table: "news_entries",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ArticlePublishedAtUtc",
            table: "news_entries",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ArticleReason",
            table: "news_entries",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "ArticleRetryAtUtc",
            table: "news_entries",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ArticleStatus",
            table: "news_entries",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ArticleText",
            table: "news_entries",
            type: "character varying(32768)",
            maxLength: 32768,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ArticleTitle",
            table: "news_entries",
            type: "character varying(256)",
            maxLength: 256,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_news_entries_OwnerId_FirstSeenAtUtc_SubscriptionId_Key",
            table: "news_entries",
            columns: new[] { "OwnerId", "FirstSeenAtUtc", "SubscriptionId", "Key" },
            descending: new[] { false, true, false, false },
            filter: "\"ArticleText\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_news_entries_OwnerId_SubscriptionId_FirstSeenAtUtc_Key",
            table: "news_entries",
            columns: new[] { "OwnerId", "SubscriptionId", "FirstSeenAtUtc", "Key" },
            filter: "\"ArticleStatus\" IS NULL OR \"ArticleRetryAtUtc\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_news_entries_OwnerId_FirstSeenAtUtc_SubscriptionId_Key",
            table: "news_entries");

        migrationBuilder.DropIndex(
            name: "IX_news_entries_OwnerId_SubscriptionId_FirstSeenAtUtc_Key",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticleAuthor",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticlePublishedAtUtc",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticleReason",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticleRetryAtUtc",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticleStatus",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticleText",
            table: "news_entries");

        migrationBuilder.DropColumn(
            name: "ArticleTitle",
            table: "news_entries");
    }
}
