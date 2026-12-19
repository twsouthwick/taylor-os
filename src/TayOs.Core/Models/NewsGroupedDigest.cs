namespace TayOs.Models;

public sealed record NewsGroupedDigest(DateTimeOffset WindowStartUtc, DateTimeOffset WindowEndUtc, string Model,
    string PromptVersion, IReadOnlyList<NewsDevelopment> Developments, bool InputLimitReached);

public sealed record NewsDevelopment(IReadOnlyList<NewsDigestStatement> Statements,
    IReadOnlyList<NewsDigestSource> Sources, bool ConflictingReports, int SourceCount, DateTimeOffset LatestCoverageUtc);

public sealed record NewsDigestStatement(string Text, IReadOnlyList<string> ArticleIds);

public sealed record NewsDigestSource(string Id, string Url, string Publisher, bool ExcerptOnly, string ContentHash,
    DateTimeOffset CoverageUtc);
