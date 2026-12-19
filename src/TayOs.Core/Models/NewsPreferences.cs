namespace TayOs.Models;

public enum NewsPreferenceKind { Topic, Source }

public enum NewsPreferenceWeight { Boost, Mute }

/// <summary>
/// An owner's boost or mute for a topic (a word or phrase in a development's statements) or a source (a publisher
/// host, including its subdomains). <see cref="Value"/> is normalized with <see cref="NewsPreferences.Normalize"/>.
/// </summary>
public sealed record NewsPreference(NewsPreferenceKind Kind, string Value, NewsPreferenceWeight Weight);

/// <summary>A development as shown in What matters, with any muted sources removed and the preferences that ranked it.</summary>
public sealed record RankedNewsDevelopment(NewsDevelopment Development, IReadOnlyList<NewsPreference> Boosts,
    IReadOnlyList<NewsPreference> MutedSources);

/// <summary>What matters after preferences: the ranked developments and how many muted topics or sources hid.</summary>
public sealed record NewsRanking(IReadOnlyList<RankedNewsDevelopment> Developments, int Hidden);

public static class NewsPreferences
{
    public const int MaxPreferences = 100;
    public const int MaxTopicLength = 64;
    public const int MaxSourceLength = 253;

    /// <summary>
    /// Returns the stored form of a topic (trimmed, single-spaced, lower case) or a source (a lower-case host without
    /// <c>www.</c>; a URL is reduced to its host), or null when the value can't be used.
    /// </summary>
    public static string? Normalize(NewsPreferenceKind kind, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl))
        {
            return null;
        }

        return kind switch
        {
            NewsPreferenceKind.Topic => NormalizeTopic(value),
            NewsPreferenceKind.Source => NormalizeSource(value.Trim()),
            _ => null,
        };
    }

    /// <summary>
    /// Applies preferences to a digest. Muted sources are left out of each development, and a development is hidden
    /// when no source remains or a muted topic appears in it. The rest rank by how many boosts match, then by
    /// distinct publishers, then by latest coverage. Refreshing feeds and the saved digest are unaffected.
    /// </summary>
    public static NewsRanking Rank(NewsGroupedDigest digest, IReadOnlyCollection<NewsPreference> preferences)
    {
        var mutedSources = Select(preferences, NewsPreferenceKind.Source, NewsPreferenceWeight.Mute);
        var boostedSources = Select(preferences, NewsPreferenceKind.Source, NewsPreferenceWeight.Boost);
        var mutedTopics = Select(preferences, NewsPreferenceKind.Topic, NewsPreferenceWeight.Mute);
        var boostedTopics = Select(preferences, NewsPreferenceKind.Topic, NewsPreferenceWeight.Boost);
        var ranked = new List<RankedNewsDevelopment>();
        var hidden = 0;
        foreach (var development in digest.Developments)
        {
            var sources = development.Sources
                .Where(source => !mutedSources.Any(muted => SourceMatches(muted.Value, source.Publisher))).ToArray();
            var kept = sources.Select(source => source.Id).ToHashSet(StringComparer.Ordinal);
            var statements = development.Statements
                .Select(statement => statement with { ArticleIds = statement.ArticleIds.Where(kept.Contains).ToArray() })
                .Where(statement => statement.ArticleIds.Count > 0).ToArray();
            if (statements.Length == 0
                || mutedTopics.Any(topic => statements.Any(statement => TopicMatches(topic.Value, statement.Text))))
            {
                hidden++;
                continue;
            }

            var boosts = boostedTopics.Where(topic => statements.Any(statement => TopicMatches(topic.Value, statement.Text)))
                .Concat(boostedSources.Where(boost => sources.Any(source => SourceMatches(boost.Value, source.Publisher))))
                .ToArray();
            var muted = mutedSources
                .Where(mute => development.Sources.Any(source => SourceMatches(mute.Value, source.Publisher))).ToArray();
            var filtered = muted.Length == 0 ? development : development with
            {
                Statements = statements,
                Sources = sources,
                SourceCount = sources.Select(source => source.Publisher).Distinct(StringComparer.Ordinal).Count(),
                LatestCoverageUtc = sources.Max(source => source.CoverageUtc),
            };
            ranked.Add(new(filtered, boosts, muted));
        }

        return new(ranked.OrderByDescending(item => item.Boosts.Count)
            .ThenByDescending(item => item.Development.SourceCount)
            .ThenByDescending(item => item.Development.LatestCoverageUtc)
            .ThenBy(item => item.Development.Sources[0].Id, StringComparer.Ordinal).ToArray(), hidden);
    }

    /// <summary>Whether the publisher host is the source or one of its subdomains.</summary>
    public static bool SourceMatches(string source, string publisher) =>
        publisher.Equals(source, StringComparison.OrdinalIgnoreCase)
        || (publisher.Length > source.Length && publisher[^(source.Length + 1)] == '.'
            && publisher.EndsWith(source, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether the topic appears in the text as whole words, ignoring case.</summary>
    public static bool TopicMatches(string topic, string text)
    {
        for (var index = text.IndexOf(topic, StringComparison.OrdinalIgnoreCase); index >= 0;
            index = text.IndexOf(topic, index + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = index + topic.Length;
            if ((index == 0 || !char.IsLetterOrDigit(text[index - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
            {
                return true;
            }
        }
        return false;
    }

    private static NewsPreference[] Select(IReadOnlyCollection<NewsPreference> preferences, NewsPreferenceKind kind,
        NewsPreferenceWeight weight) =>
        preferences.Where(preference => preference.Kind == kind && preference.Weight == weight).ToArray();

    private static string? NormalizeTopic(string value)
    {
        var topic = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        return topic.Length <= MaxTopicLength && topic.Any(char.IsLetterOrDigit) ? topic : null;
    }

    private static string? NormalizeSource(string value)
    {
        if (!Uri.TryCreate(value.Contains("://", StringComparison.Ordinal) ? value : "https://" + value, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0 || uri.HostNameType != UriHostNameType.Dns
            || (!value.Contains("://", StringComparison.Ordinal) && (uri.PathAndQuery != "/" || uri.Fragment.Length != 0
                || !uri.IsDefaultPort)))
        {
            return null;
        }

        var host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        if (host.StartsWith("www.", StringComparison.Ordinal))
        {
            host = host[4..];
        }
        return host.Length is > 0 and <= MaxSourceLength && host.Contains('.') ? host : null;
    }
}
