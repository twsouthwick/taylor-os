using Microsoft.EntityFrameworkCore;
using TayOs.Data;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class TextQuerySqlTests
{
    private readonly IDatabaseTextQueries _text = new PostgresTextQueries();

    [Theory]
    [InlineData(@"\")]
    [InlineData(null)]
    public void LikeRetainsTheOriginalCaseAndEscapeSemantics(string? escape)
    {
        // Arrange
        using var db = NewContext();
        const string escaped = @"%Off\%\_\\SALE%";
        string pattern = escaped;
        var rows = db.Set<MailRow>();
        var previous = escape is null
            ? rows.Where(m => EF.Functions.ILike(m.Subject, pattern))
            : rows.Where(m => EF.Functions.ILike(m.Sender, pattern, "\\") || EF.Functions.ILike(m.Subject, pattern, "\\"));
        var query = escape is null
            ? _text.WhereCaseInsensitiveLike(rows, pattern, null, m => m.Subject)
            : _text.WhereCaseInsensitiveLike(rows, pattern, escape, m => m.Sender, m => m.Subject);

        // Act
        var sql = query.ToQueryString();

        // Assert
        Assert.Equal(previous.ToQueryString(), sql);
        Assert.Contains(escaped, sql, StringComparison.Ordinal);
        Assert.Contains(escape is null ? "ESCAPE ''" : @"ESCAPE '\'", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void KeysetPagingKeepsTheBinaryCollationForFilteringAndOrdering()
    {
        // Arrange
        using var db = NewContext();
        string cursor = "t:Z";
        var rows = db.Set<MailRow>();
        var previous = rows.Select(m => EF.Functions.Collate(m.ConversationId == null ? "m:" + m.Id : "t:" + m.ConversationId, "C"));
        var keys = _text.CollateStableKeys(rows.Select(m => m.ConversationId == null ? "m:" + m.Id : "t:" + m.ConversationId));
        static IQueryable<string> Page(IQueryable<string> source, string after) =>
            source.Where(key => string.Compare(key, after) > 0).Distinct().OrderBy(key => key).Take(1);

        // Act
        var sql = Page(keys, cursor).ToQueryString();

        // Assert
        Assert.Equal(Page(previous, cursor).ToQueryString(), sql);
        Assert.Contains("SELECT DISTINCT", sql, StringComparison.Ordinal);
        Assert.Contains("COLLATE \"C\" >", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY", sql, StringComparison.Ordinal);
    }

    private static QueryContext NewContext() =>
        new(new DbContextOptionsBuilder<QueryContext>().UseTaylorOsPostgres("Host=offline.invalid;Database=unused").Options);

    private sealed class QueryContext(DbContextOptions<QueryContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<MailRow>().HasKey(m => m.Id);
    }

    private sealed record MailRow(string Id, string Sender, string Subject, string? ConversationId);
}
