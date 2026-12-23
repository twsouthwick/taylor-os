namespace TayOs.News;

internal static class NewsDigestResult
{
    private const string Section = "news.digest";

    internal static JobResult WithNewsDigest(this JobResult result, NewsGroupedDigest digest) =>
        result.WithSection(Section, digest);

    internal static NewsGroupedDigest? GetNewsDigest(this JobResult result) =>
        result.GetSection<NewsGroupedDigest>(Section) ?? result.GetSection<NewsGroupedDigest>("NewsDigest");
}
