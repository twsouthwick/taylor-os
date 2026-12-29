using System.Globalization;
using System.Text.RegularExpressions;
using TayOs.Traffic;

namespace TayOs.Provider.Wsdot;

internal sealed partial record WsdotCameraGroups(IReadOnlyList<TrafficCameraGroup> Summaries,
    IReadOnlyDictionary<string, IReadOnlyList<TrafficCameraListing>> ById)
{
    internal static WsdotCameraGroups Create(IReadOnlyList<WsdotCamera> cameras)
    {
        var groups = cameras.GroupBy(camera => Classify(camera.Name))
            .OrderBy(group => group.Key.Category)
            .ThenBy(group => group.Key.Number)
            .ThenBy(group => group.Key.Suffix, StringComparer.Ordinal);
        List<TrafficCameraGroup> summaries = [];
        Dictionary<string, IReadOnlyList<TrafficCameraListing>> byId = new(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var listings = Array.AsReadOnly(group.Select(camera => new TrafficCameraListing(camera.Id, camera.Name)).ToArray());
            summaries.Add(new(group.Key.Id, group.Key.Name, listings.Count));
            byId.Add(group.Key.Id, listings);
        }
        return new(summaries.AsReadOnly(), byId);
    }

    private static GroupKey Classify(string name)
    {
        var match = RoutePrefix().Match(name);
        if (match.Success && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            var prefix = match.Groups[1].Value.ToUpperInvariant();
            var suffix = match.Groups[3].Value.ToUpperInvariant();
            var route = number.ToString(CultureInfo.InvariantCulture) + suffix;
            return prefix switch
            {
                "I-" => new(0, number, suffix, "i-" + route, "I-" + route),
                "US" => new(1, number, suffix, "us-" + route, "US " + route),
                _ => new(2, number, suffix, "sr-" + route, "SR " + route),
            };
        }
        if (name.StartsWith("WSF ", StringComparison.OrdinalIgnoreCase))
            return new(3, 0, "", "ferries", "Washington State Ferries");
        if (name.Contains("Airport", StringComparison.OrdinalIgnoreCase) || name.Contains("Airfield", StringComparison.OrdinalIgnoreCase))
            return new(4, 0, "", "airports", "Airports");
        return new(5, 0, "", "other", "Other");
    }

    [GeneratedRegex(@"^(I-|US|SR) *([0-9]+)([A-Z]?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RoutePrefix();

    private readonly record struct GroupKey(int Category, int Number, string Suffix, string Id, string Name);
}
