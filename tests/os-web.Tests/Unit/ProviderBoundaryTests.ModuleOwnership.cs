using System.Reflection;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TayOs.Agents;
using TayOs.Ai;
using TayOs.Data;
using TayOs.Jobs;
using TayOs.Models;
using TayOs.Panes.Tests;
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
        ["Agents"] = ["TayOs.Services.Agents", "TayOs.Models.AgentRunSource"],
        ["Calendar"] = ["TayOs.Calendar", "TayOs.Models.Calendar*", "TayOs.Services.Calendar*", "TayOs.Services.ProviderCalendar",
            "TayOs.Services.AgendaDay"],
        ["Mail"] = ["TayOs.Mail", "TayOs.Models.InboxBriefing", "TayOs.Models.Briefing*", "TayOs.Models.InboxTriageStatus",
            "TayOs.Models.InboxDigestSummary", "TayOs.Models.CleanupChatTurn", "TayOs.Services.InboxText"],
        ["News"] = ["TayOs.Services.News", "TayOs.Models.News*", "TayOs.Models.RankedNewsDevelopment"],
        ["Today"] = ["TayOs.Today", "TayOs.Models.TodayPaper*"],
        ["Weather"] = ["TayOs.Weather", "TayOs.Services.Weather"],
    };

    // Account provider IDs, which belong in their providers.
    private static readonly string[] VendorIds = ["graph", "google"];

    // Narrow Core contracts that a scanned project genuinely shares, as "<scanned assembly> -> <Core type>" and the reason
    // it's allowed. Add an entry only after review; prefer an extension point that the owner registers.
    private static readonly Dictionary<string, string> SharedModuleContracts = new(StringComparer.Ordinal)
    {
        ["TayOs.Today -> TayOs.Services.Weather.IDailyWeather"] =
            "Today Paper's weather strip reads the Weather module's daily forecast; #507 decides whether Weather becomes a section contributor.",
        ["TayOs.Today -> TayOs.Services.Weather.DailyWeather"] = "The forecast IDailyWeather returns, saved with each Today edition.",
        ["TayOs.Today -> TayOs.Services.Weather.DailyWeatherUnavailableException"] = "How IDailyWeather reports a missing forecast.",
    };

    // The ratchet: today's violations as "#<issue> <source type> -> <module or vendor ID>", grouped by the sub-issue of #502
    // that removes them. The PR that delivers each issue removes its own lines: the test fails when an entry no longer
    // occurs, and when shared code adds a violation that isn't listed. Don't add lines for new code.
    private static readonly string[] KnownOwnershipViolations =
    [
        // #503: modules register their own agent read tools and source scopes.
        "#503 TayOs.Agents.AgentSourceAccess -> Calendar",
        "#503 TayOs.Agents.AgentSourceAccess -> Mail",
        "#503 TayOs.Agents.AgentSourceAccess -> News",
        "#503 TayOs.Agents.AgentSourceChoices -> Calendar",
        "#503 TayOs.Agents.AgentSourceChoices -> Mail",
        "#503 TayOs.Agents.AgentSourceChoices -> News",
        "#503 TayOs.Agents.ReadAgentCalendar -> Calendar",
        "#503 TayOs.Agents.ReadAgentMail -> Mail",
        "#503 TayOs.Agents.ReadAgentNews -> News",

        // #504: agent workflows project their own run results.
        "#504 TayOs.Agents.AgentRunHistory -> News",

        // #507: Today Paper sections come from registered module contributors.
        "#507 TayOs.Today.TodayPaperCurationJobHandler -> Calendar",
        "#507 TayOs.Today.TodayPaperCurationJobHandler -> Mail",
        "#507 TayOs.Today.TodayPaperCurationJobHandler -> News",
        "#507 TayOs.Today.TodayPaperCurationRegistration -> Calendar",
        "#507 TayOs.Today.TodayPaperDailyAdmission -> Calendar",
        "#507 TayOs.Today.TodayPaperDailyCuration -> Calendar",
        "#507 TayOs.Today.TodayPaperScheduleStore -> Calendar",
        "#507 TayOs.Today.TodayPaperSnapshot -> Calendar",
        "#507 TayOs.Today.TodayPaperSource -> Calendar",
        "#507 TayOs.Today.TodayPaperSource -> Mail",
        "#507 TayOs.Today.TodayPaperSource -> News",

        // #508: job registrations own their admission, labels and session policy.
        "#508 TayOs.Jobs.AgentOrchestrator -> Calendar",
        "#508 TayOs.Jobs.AgentOrchestrator -> News",
        "#508 TayOs.Jobs.JobAdmission -> News",
        "#508 TayOs.Jobs.JobWorker -> Mail",
        "#508 TayOs.Jobs.JobWorker -> News",
        "#508 TayOs.Jobs.JobWorker -> Today",
        "#508 TayOs.Jobs.SyntheticDashboardJobHandler -> Mail",

        // #510: providers own account scopes.
        "#510 TayOs.Services.ConnectedAccountScopes -> \"graph\"",
        "#510 TayOs.Services.ConnectedAccountSettings -> \"google\"",
        "#510 TayOs.Services.ConnectedAccountSettings -> \"graph\"",

        // #511: module job data moves to named result sections and typed payloads.
        "#511 TayOs.Jobs.JobQueue -> Mail",
        "#511 TayOs.Services.DashboardJobPayload -> Calendar",
        "#511 TayOs.Services.DashboardJobPayload -> Mail",
        "#511 TayOs.Services.JobResult -> Mail",
        "#511 TayOs.Services.JobResult -> News",
    ];

    private static readonly int[] OwnershipStories = [503, 504, 505, 507, 508, 509, 510, 511];

    [Fact]
    public void SharedCodeDoesNotNameModulesOrVendors()
    {
        var violations = FindOwnershipViolations(SharedOwnershipScan());
        var known = KnownOwnershipViolations.Select(ParseKnownOwnershipViolation).ToArray();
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

        Assert.True(report.Count == 0, string.Join(Environment.NewLine, report));
    }

    [Fact]
    public void ReviewedSharedModuleContractsAreStillUsed()
    {
        var used = SharedOwnershipScan()
            .SelectMany(scan => scan.Types.SelectMany(type => PaneNamespaceBoundary.DependenciesOf(type)
                .Select(dependency => $"{scan.Assembly.GetName().Name} -> {dependency.Target.FullName}")))
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(SharedModuleContracts, contract =>
        {
            Assert.False(string.IsNullOrWhiteSpace(contract.Value), $"{contract.Key} needs a reason.");
            Assert.Contains(contract.Key, used);
        });
    }

    [Fact]
    public void OwnershipViolationsReportSourceMemberAndTarget()
    {
        var fixture = typeof(ModuleOwnershipFixture).Assembly.GetTypes()
            .Where(type => Outermost(type) == typeof(ModuleOwnershipFixture)).ToArray();
        var violations = FindOwnershipViolations([new(typeof(ModuleOwnershipFixture).Assembly, null, fixture)]);
        var source = typeof(ModuleOwnershipFixture).FullName;

        Assert.Equal(
            [
                $"{source} -> \"google\" (via {source}.Vendor)",
                $"{source} -> \"graph\" (via {source}.Read body)",
                $"{source} -> Mail: \"deleteditems\" ({typeof(OutlookCleanupDestination).FullName}.DeletedItems) (via {source}.Destination body)",
                $"{source} -> Mail: {typeof(CleanupPlanStatus).FullName} (via {source}+<>c.<get_Status>b__5_0 body)",
                $"{source} -> News: {typeof(TayOs.Models.NewsJobKinds).FullName} (via {source}.Kind body)",
            ],
            violations.Select(violation => violation.ToString()));
        Assert.Equal(["\"google\"", "\"graph\""],
            FindOwnershipViolations([new(typeof(ModuleOwnershipFixture).Assembly, "Mail", fixture)])
                .Where(violation => violation.Target != "News").Select(violation => violation.Target));
    }

    private sealed record OwnershipScan(Assembly Assembly, string? Area, Type[] Types);

    private sealed record OwnershipViolation(string Source, string Target, string Detail, IReadOnlyList<string> Vias)
    {
        public string Key => $"{Source} -> {Target}";

        public override string ToString() => $"{Source} -> {Detail} (via {string.Join(", ", Vias)})";
    }

    // The platform services, the SDK, the host's Services folder and the modules that combine other modules' output.
    private static IEnumerable<OwnershipScan> SharedOwnershipScan()
    {
        OwnershipScan Scan(Assembly assembly, string? area, Func<Type, bool>? include = null) =>
            new(assembly, area, assembly.GetTypes().Where(include ?? (_ => true)).ToArray());

        yield return Scan(typeof(JobsModule).Assembly, null);
        yield return Scan(typeof(AiRegistration).Assembly, null);
        yield return Scan(typeof(TayOsDbContext).Assembly, null, type => !IsMigration(Outermost(type)));
        yield return Scan(typeof(ITayOsBuilder).Assembly, null);
        yield return Scan(typeof(DashboardHost).Assembly, null, type => Outermost(type).Namespace == "TayOs.Services");
        yield return Scan(typeof(AgentsModule).Assembly, "Agents");
        yield return Scan(typeof(TodayModule).Assembly, "Today");
    }

    // Data owns every module's migrations, their snapshots and the per-module migration contexts that build them.
    private static bool IsMigration(Type type) =>
        type.Namespace?.StartsWith("TayOs.Persistence.Migrations", StringComparison.Ordinal) == true
        || typeof(Migration).IsAssignableFrom(type) || typeof(ModelSnapshot).IsAssignableFrom(type)
        || type.Name == "PostgresPluginMigrations" || type.BaseType?.Name == "PluginMigrationsDbContext";

    private static IReadOnlyList<OwnershipViolation> FindOwnershipViolations(IEnumerable<OwnershipScan> scans)
    {
        var core = typeof(TayOsUser).Assembly;
        // Module constants are inlined where they're used, so they're found by value.
        var constants = core.GetTypes()
            .Where(type => AreaOf(type) is not null)
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(field => field.IsLiteral && field.GetRawConstantValue() is string)
                .Select(field => (Value: (string)field.GetRawConstantValue()!, Area: AreaOf(type)!, Name: $"{type.FullName}.{field.Name}")))
            .ToLookup(constant => constant.Value, StringComparer.Ordinal);

        var found = new List<(string Source, string Target, string Detail, string Via)>();
        foreach (var scan in scans)
        {
            var assembly = scan.Assembly.GetName().Name;
            foreach (var type in scan.Types)
            {
                var source = Outermost(type).FullName ?? type.Name;
                foreach (var dependency in PaneNamespaceBoundary.DependenciesOf(type))
                {
                    if (dependency.Target.Assembly == core && AreaOf(dependency.Target) is { } area && area != scan.Area
                        && !SharedModuleContracts.ContainsKey($"{assembly} -> {dependency.Target.FullName}"))
                    {
                        found.Add((source, area, $"{area}: {dependency.Target.FullName}", dependency.Via));
                    }
                }

                foreach (var literal in PaneNamespaceBoundary.StringLiteralsOf(type))
                {
                    if (VendorIds.FirstOrDefault(id => string.Equals(id, literal.Value, StringComparison.OrdinalIgnoreCase)) is { } vendor)
                        found.Add((source, $"\"{vendor}\"", $"\"{vendor}\"", literal.Via));
                    foreach (var constant in constants[literal.Value].Where(constant => constant.Area != scan.Area))
                        found.Add((source, constant.Area, $"{constant.Area}: \"{constant.Value}\" ({constant.Name})", literal.Via));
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
