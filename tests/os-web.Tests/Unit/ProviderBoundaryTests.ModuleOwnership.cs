using System.Reflection;
using TayOs.Agents;
using TayOs.Ai;
using TayOs.Components.Panes;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.Panes.Tests;
using TayOs.ServiceDefaults;
using TayOs.Services;
using TayOs.Today;
using Xunit;

namespace TayOs.Tests.Unit;

// Owners contribute their behavior; shared code doesn't name modules or providers. See "Module and provider ownership"
// in DEVELOPER.md.
public sealed partial class ProviderBoundaryTests
{
    // The Core namespaces and types each module owns. A namespace covers its sub-namespaces; a type pattern ending in '*'
    // matches by prefix. Shared code may use only its own area.
    private static readonly Dictionary<string, string[]> ModuleAreas = new(StringComparer.Ordinal)
    {
        ["Agents"] = ["TayOs.Services.Agents"],
        ["Calendar"] = ["TayOs.Calendar", "TayOs.Models.Calendar*", "TayOs.Services.Calendar*", "TayOs.Services.ProviderCalendar",
            "TayOs.Services.AgendaDay"],
        ["Mail"] = ["TayOs.Mail", "TayOs.Models.InboxBriefing", "TayOs.Models.Briefing*", "TayOs.Models.InboxTriageStatus",
            "TayOs.Models.InboxDigestSummary", "TayOs.Models.CleanupChatTurn", "TayOs.Services.InboxText"],
        ["News"] = ["TayOs.Services.News", "TayOs.Models.News*", "TayOs.Models.RankedNewsDevelopment"],
        ["Tasks"] = ["TayOs.Tasks"],
        ["Today"] = ["TayOs.Today", "TayOs.Models.TodayPaper*"],
        ["Traffic"] = ["TayOs.Traffic"],
        ["Mountains"] = ["TayOs.Mountains"],
        ["Weather"] = ["TayOs.Weather", "TayOs.Services.Weather"],
    };

    // Account provider IDs, which belong in their providers.
    private static readonly string[] VendorIds = ["graph", "google", "github"];

    // The ratchet: today's violations as "#<issue> <source type> -> <target type, constant or vendor ID>", grouped by the sub-issue of #502
    // that removes them. The PR that delivers each issue removes its own lines: the test fails when an entry no longer
    // occurs, and when shared code adds a violation that isn't listed. Don't add lines for new code.
    private static readonly string[] KnownOwnershipViolations =
    [
    ];

    private static readonly int[] OwnershipStories = [503, 504, 505, 507, 508, 509, 510, 511];

    [Fact]
    public void SharedCodeDoesNotNameModulesOrVendors()
    {
        // Arrange
        var scans = SharedOwnershipScan();

        // Act
        var report = CompareWithAllowlist(FindOwnershipViolations(scans), KnownOwnershipViolations);

        // Assert
        Assert.True(report.Count == 0, string.Join(Environment.NewLine, report));
    }

    [Fact]
    public void OwnershipViolationsReportSourceMemberAndTarget()
    {
        // Arrange
        var fixture = OwnershipFixtureTypes();
        var source = typeof(ModuleOwnershipFixture).FullName;

        // Act
        var violations = FindOwnershipViolations([new(null, fixture)]);

        // Assert
        Assert.Equal(
            [
                $"{source} -> \"google\" (via {source}.Vendor)",
                $"{source} -> \"graph\" (via {source}.Read body)",
                $"{source} -> Mail: \"deleteditems\" ({typeof(OutlookCleanupDestination).FullName}.DeletedItems) (via {source}.Destination body)",
                $"{source} -> Mail: {typeof(CleanupPlanStatus).FullName} (via {source}+<>c.<get_Status>b__5_0 body)",
                $"{source} -> News: {typeof(TayOs.Models.NewsJobKinds).FullName} (via {source}.Kind body)",
            ],
            violations.Select(violation => violation.ToString()));
    }

    [Fact]
    public void OwnershipViolationsIgnoreTargetsInTheScannedArea()
    {
        // Arrange
        var fixture = OwnershipFixtureTypes();

        // Act
        var violations = FindOwnershipViolations([new("Mail", fixture)]);

        // Assert
        Assert.Equal(["\"google\"", "\"graph\""],
            violations.Where(violation => !violation.Detail.StartsWith("News:", StringComparison.Ordinal)).Select(violation => violation.Target));
    }

    [Fact]
    public void AllowlistedTargetsDoNotAdmitNewTargetsInTheSameModule()
    {
        // Arrange
        var violations = FindOwnershipViolations([new(null, OwnershipFixtureTypes())]);
        var source = typeof(ModuleOwnershipFixture).FullName;
        string[] allowlist = FixtureAllowlist();

        // Act
        var report = CompareWithAllowlist(violations, allowlist);

        // Assert
        // CleanupPlanStatus is another Mail target from a source that already has an allowlisted Mail target.
        var added = Assert.Single(report.Skip(1));
        Assert.StartsWith($"{source} -> Mail: {typeof(CleanupPlanStatus).FullName} (via ", added, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowlistingTheNewTargetClearsTheReport()
    {
        // Arrange
        var violations = FindOwnershipViolations([new(null, OwnershipFixtureTypes())]);
        var source = typeof(ModuleOwnershipFixture).FullName;
        string[] allowlist = [.. FixtureAllowlist(), $"#509 {source} -> {typeof(CleanupPlanStatus).FullName}"];

        // Act
        var report = CompareWithAllowlist(violations, allowlist);

        // Assert
        Assert.Empty(report);
    }

    private static Type[] OwnershipFixtureTypes() =>
        typeof(ModuleOwnershipFixture).Assembly.GetTypes()
            .Where(type => Outermost(type) == typeof(ModuleOwnershipFixture)).ToArray();

    private static string[] FixtureAllowlist()
    {
        var source = typeof(ModuleOwnershipFixture).FullName;
        return
        [
            $"#509 {source} -> \"google\"",
            $"#509 {source} -> \"graph\"",
            $"#509 {source} -> {typeof(OutlookCleanupDestination).FullName}.DeletedItems",
            $"#508 {source} -> {typeof(TayOs.Models.NewsJobKinds).FullName}",
        ];
    }

    private sealed record OwnershipScan(string? Area, Type[] Types);

    private sealed record OwnershipViolation(string Source, string Target, string Detail, IReadOnlyList<string> Vias)
    {
        public string Key => $"{Source} -> {Target}";

        public override string ToString() => $"{Source} -> {Detail} (via {string.Join(", ", Vias)})";
    }

    // The platform services, the SDK, the host's Services folder and the modules that combine other modules' output.
    private static IEnumerable<OwnershipScan> SharedOwnershipScan()
    {
        OwnershipScan Scan(Assembly assembly, string? area, Func<Type, bool>? include = null) =>
            new(area, assembly.GetTypes().Where(include ?? (_ => true)).ToArray());

        yield return Scan(typeof(JobsModule).Assembly, null);
        yield return Scan(typeof(AiRegistration).Assembly, null);
        yield return Scan(typeof(TayOsDbContext).Assembly, null);
        yield return Scan(typeof(ITayOsBuilder).Assembly, null);
        yield return Scan(typeof(DashboardHost).Assembly, null,
            type => Outermost(type).Namespace == "TayOs.Services" || IsFeatureChainCode(type));
        foreach (var assembly in new[] { typeof(TayOsUser).Assembly, typeof(PostgresPersistence).Assembly,
            typeof(ServiceDefaultsExtensions).Assembly, typeof(PaneComponent).Assembly })
        {
            yield return Scan(assembly, null, IsFeatureChainCode);
        }
        yield return Scan(typeof(AgentsModule).Assembly, "Agents");
        yield return Scan(typeof(TodayModule).Assembly, "Today");
    }

    private static IReadOnlyList<OwnershipViolation> FindOwnershipViolations(IEnumerable<OwnershipScan> scans)
    {
        var core = typeof(TayOsUser).Assembly;
        var moduleIds = ModuleEntryPoints.Select(type => type.Name[..^"Module".Length]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var implementationNames = ProviderEntryPoints.Concat(ModuleEntryPoints)
            .Select(type => type.Assembly).ToHashSet();
        var featureIds = core.GetTypes().Where(type => type.IsInterface && type.Name.EndsWith("Feature", StringComparison.Ordinal))
            .Select(type => type.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Module constants are inlined where they're used, so they're found by value.
        var constants = core.GetTypes()
            .Where(type => AreaOf(type) is not null)
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Select(field => (Value: PaneNamespaceBoundary.ReadStringConstant(field), Area: AreaOf(type)!, Name: $"{type.FullName}.{field.Name}")))
            .Where(constant => constant.Value is not null)
            .ToLookup(constant => constant.Value!, StringComparer.Ordinal);

        var found = new List<(string Source, string Target, string Detail, string Via)>();
        foreach (var scan in scans)
        {
            foreach (var type in scan.Types)
            {
                var source = Outermost(type).FullName ?? type.Name;
                var sharedChainCode = scan.Area is null && IsFeatureChainCode(type);
                foreach (var dependency in PaneNamespaceBoundary.DependenciesOf(type))
                {
                    if (sharedChainCode && implementationNames.Contains(dependency.Target.Assembly))
                        found.Add((source, dependency.Target.FullName!, dependency.Target.FullName!, dependency.Via));
                    if (dependency.Target.Assembly == core && AreaOf(dependency.Target) is { } area && area != scan.Area)
                    {
                        found.Add((source, dependency.Target.FullName!, $"{area}: {dependency.Target.FullName}", dependency.Via));
                    }
                }

                foreach (var literal in PaneNamespaceBoundary.StringLiteralsOf(type))
                {
                    if (VendorIds.FirstOrDefault(id => string.Equals(id, literal.Value, StringComparison.OrdinalIgnoreCase)) is { } vendor)
                        found.Add((source, $"\"{vendor}\"", $"\"{vendor}\"", literal.Via));
                    if (sharedChainCode && (moduleIds.Contains(literal.Value) || featureIds.Contains(literal.Value)))
                        found.Add((source, $"\"{literal.Value}\"", $"\"{literal.Value}\"", literal.Via));
                    foreach (var constant in constants[literal.Value].Where(constant => constant.Area != scan.Area))
                        found.Add((source, constant.Name, $"{constant.Area}: \"{constant.Value}\" ({constant.Name})", literal.Via));
                }
            }
        }

        return found
            .GroupBy(item => (item.Source, item.Target, item.Detail))
            .Select(group => new OwnershipViolation(group.Key.Source, group.Key.Target, group.Key.Detail,
                group.Select(item => item.Via).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()))
            .OrderBy(violation => violation.ToString(), StringComparer.Ordinal)
            .ToArray();
    }

    private static string? AreaOf(Type type)
    {
        type = Outermost(type);
        var ns = type.Namespace ?? "";
        var name = type.FullName ?? "";
        foreach (var (area, owned) in ModuleAreas)
        {
            foreach (var entry in owned)
            {
                if (entry.EndsWith('*') ? name.StartsWith(entry[..^1], StringComparison.Ordinal)
                    : ns == entry || ns.StartsWith(entry + ".", StringComparison.Ordinal) || name == entry)
                {
                    return area;
                }
            }
        }

        return null;
    }

    private static Type Outermost(Type type)
    {
        while (!type.IsGenericParameter && type.DeclaringType is { } outer)
            type = outer;
        return type;
    }

    // Each violation is keyed by its source type and concrete target, so an allowlisted entry doesn't admit a new target in
    // the same module. Members aren't part of the key: compiler-generated names change with unrelated edits.
    private static List<string> CompareWithAllowlist(IReadOnlyList<OwnershipViolation> violations, IEnumerable<string> allowlist)
    {
        var known = allowlist.Select(ParseKnownOwnershipViolation).ToArray();
        Assert.Equal(known.Length, known.Select(entry => entry.Key).Distinct(StringComparer.Ordinal).Count());

        var allowed = known.Select(entry => entry.Key).ToHashSet(StringComparer.Ordinal);
        var added = violations.Where(violation => !allowed.Contains(violation.Key)).Select(violation => violation.ToString()).ToArray();
        var found = violations.Select(violation => violation.Key).ToHashSet(StringComparer.Ordinal);
        var stale = known.Where(entry => !found.Contains(entry.Key)).Select(entry => entry.Line).ToArray();

        var report = new List<string>();
        if (added.Length > 0)
        {
            report.Add("Shared code must not name another module's Core contracts or constants, or a vendor ID. Add a TayOs.Plugins "
                + "extension point that the owner registers in its Add<Area>() instead. See \"Module and provider ownership\" in "
                + "DEVELOPER.md:");
            report.AddRange(added);
        }

        if (stale.Length > 0)
        {
            report.Add("These module ownership allowlist entries no longer occur. Remove them from KnownOwnershipViolations:");
            report.AddRange(stale);
        }

        return report;
    }

    private static (string Line, string Key) ParseKnownOwnershipViolation(string line)
    {
        var space = line.IndexOf(' ');
        Assert.True(line.StartsWith('#') && space > 1 && int.TryParse(line[1..space], out var issue) && OwnershipStories.Contains(issue),
            $"'{line}' must start with the #502 sub-issue that removes it: {string.Join(", ", OwnershipStories.Select(story => $"#{story}"))}.");
        return (line, line[(space + 1)..]);
    }
}

// Shared code that names a vendor ID, a module's Core types and a module's inlined constant, for the ratchet's own test.
internal static class ModuleOwnershipFixture
{
    private const string Vendor = "google";

    public static string Read(bool outlook) => outlook ? "graph" : "googleapis";

    public static string Destination() => OutlookCleanupDestination.DeletedItems;

    public static object Kind() => TayOs.Models.NewsJobKinds.RefreshNews;

    public static Func<object> Status => () => CleanupPlanStatus.Applied;
}
