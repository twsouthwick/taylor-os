namespace TayOs.Services.News;

internal sealed record FeedValidators(string Url, string? ETag, DateTimeOffset? LastModified);

/// <summary>
/// <paramref name="CanonicalUrl"/> follows only an unbroken chain of permanent (301/308) redirects
/// from the requested URL; <paramref name="FinalUrl"/> is where the body was actually served.
/// </summary>
