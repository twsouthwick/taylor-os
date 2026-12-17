using System.Globalization;
using System.Text;

namespace TayOs.Services.News;

internal sealed class RobotsPolicy(IReadOnlyList<RobotsPolicy.Rule> rules, TimeSpan delay)
{
    internal static RobotsPolicy AllowAll { get; } = new([], TimeSpan.Zero);
    internal TimeSpan Delay { get; } = delay;

    internal static RobotsPolicy Parse(byte[] body)
    {
        if (body.Length > 512 * 1024)
        {
            throw new FeedInputException("The publisher's robots.txt exceeds 512 KiB.");
        }
        var text = Encoding.UTF8.GetString(body).TrimStart('\uFEFF');
        if (text.AsSpan().TrimStart().StartsWith("<"))
        {
            throw new FeedInputException("The publisher did not return a readable robots.txt.");
        }

        var groups = new List<Group>();
        Group? group = null;
        var hasDirectives = false;
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.AsSpan();
            if (line.IndexOf('#') is var comment and >= 0)
            {
                line = line[..comment];
            }
            var colon = line.IndexOf(':');
            if (colon < 0)
            {
                continue;
            }
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("user-agent", StringComparison.OrdinalIgnoreCase))
            {
                if (group is null || hasDirectives)
                {
                    group = new Group();
                    groups.Add(group);
                    hasDirectives = false;
                }
                group.Agents.Add(value.ToString());
            }
            else if (group is not null)
            {
                var allow = name.Equals("allow", StringComparison.OrdinalIgnoreCase);
                if (allow || name.Equals("disallow", StringComparison.OrdinalIgnoreCase))
                {
                    hasDirectives = true;
                    if (value.StartsWith("/"))
                    {
                        if (value.Length > 2048)
                        {
                            throw new FeedInputException("The publisher's robots.txt contains an oversized rule.");
                        }
                        group.Rules.Add(new Rule(Normalize(value.ToString()), allow));
                    }
                }
                else if (name.Equals("crawl-delay", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
                    && seconds > 0)
                {
                    hasDirectives = true;
                    // Reserve safely even for a delay larger than the request deadline.
                    group.Delay = TimeSpan.FromSeconds(Math.Max(group.Delay.TotalSeconds, Math.Min(seconds, 365 * 86400)));
                }
            }
        }

        var selected = groups.Where(g => g.Agents.Contains(PublicHttpFetcher.Crawler, StringComparer.OrdinalIgnoreCase)).ToArray();
        if (selected.Length == 0)
        {
            selected = groups.Where(g => g.Agents.Contains("*")).ToArray();
        }
        return new RobotsPolicy(selected.SelectMany(g => g.Rules).ToArray(),
            selected.Select(g => g.Delay).DefaultIfEmpty().Max());
    }

    internal bool Allows(string pathAndQuery)
    {
        var target = Normalize(pathAndQuery);
        Rule? best = null;
        foreach (var rule in rules)
        {
            if ((best is null || rule.Length > best.Length || (rule.Length == best.Length && rule.Allow))
                && rule.Matches(target))
            {
                best = rule;
            }
        }
        return best?.Allow ?? true;
    }

    private static string Normalize(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '%' && i + 2 < value.Length && byte.TryParse(value.AsSpan(i + 1, 2),
                NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var octet))
            {
                if (char.IsAsciiLetterOrDigit((char)octet) || (char)octet is '-' or '.' or '_' or '~')
                {
                    result.Append((char)octet);
                }
                else
                {
                    result.Append('%').Append(octet.ToString("X2", CultureInfo.InvariantCulture));
                }
                i += 2;
            }
            else if (ch >= 128)
            {
                var rune = Rune.GetRuneAt(value, i);
                result.Append(Uri.EscapeDataString(rune.ToString()));
                i += rune.Utf16SequenceLength - 1;
            }
            else if (ch == '%')
            {
                result.Append("%25");
            }
            else
            {
                result.Append(ch);
            }
        }
        return result.ToString();
    }

    internal sealed class Rule(string pattern, bool allow)
    {
        internal bool Allow { get; } = allow;
        internal int Length { get; } = pattern.Length - 2 * pattern.Count(ch => ch == '%');

        internal bool Matches(string target)
        {
            var end = pattern.EndsWith('$');
            var length = end ? pattern.Length - 1 : pattern.Length;
            var (p, t, star, retry) = (0, 0, -1, 0);
            while (t < target.Length)
            {
                if (!end && p == length)
                {
                    return true;
                }
                if (p < length && pattern[p] == '*')
                {
                    (star, retry) = (p++, t);
                }
                else if (p < length && pattern[p] == target[t])
                {
                    p++;
                    t++;
                }
                else if (star >= 0)
                {
                    (p, t) = (star + 1, ++retry);
                }
                else
                {
                    return false;
                }
            }
            while (p < length && pattern[p] == '*')
            {
                p++;
            }
            return p == length;
        }
    }

    private sealed class Group
    {
        internal List<string> Agents { get; } = [];
        internal List<Rule> Rules { get; } = [];
        internal TimeSpan Delay { get; set; }
    }
}
