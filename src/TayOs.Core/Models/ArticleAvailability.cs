namespace TayOs.Services;

public enum ArticleAvailability
{
    FullArticle = 1,
    FeedExcerptOnly,
    // 3 was SignInRequired. Stored values keep their numbers.
    Unavailable = 4
}
