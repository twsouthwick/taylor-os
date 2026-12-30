namespace TayOs.News;

internal static class SourceArticleExtensions
{
    /// <summary>The text a summary may use: none for private feeds, and only the excerpt for signed-in articles.</summary>
    internal static string? SummaryInput(this SourceArticle article, string? excerpt) =>
        article.FromPrivateFeed ? null : article.CredentialOrigin is null ? article.Article?.Text ?? excerpt : excerpt;
}
