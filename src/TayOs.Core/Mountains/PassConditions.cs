using Microsoft.AspNetCore.Http.Features;

namespace TayOs.Mountains;

/// <summary>Reads the three closest reported mountain passes to a saved resort, nearest first.</summary>
public interface IPassConditionsFeature
{
    /// <summary>Returns null if no source could be read.</summary>
    Task<PassConditionsReport?> ReadAsync(CancellationToken ct);
}

public sealed record PassConditionsReport(IReadOnlyList<MountainPassCondition> Passes)
{
    public IReadOnlyList<string> SetupServiceIds { get; init; } = [];
}

public sealed record PassConditionsCredit(string Name);

public enum PassRestrictionKind { None, Restricted, Closed }

public sealed record PassDirectionRestriction(string Direction, string Text, PassRestrictionKind Kind);

/// <summary>Elevation in metres, temperature in Celsius and straight-line distance in kilometres.</summary>
public sealed record MountainPassCondition(string Name, double Distance, double? Elevation, string? RoadCondition,
    IReadOnlyList<PassDirectionRestriction> Restrictions, double? Temperature, DateTimeOffset Updated,
    Uri Link, PassConditionsCredit Credit, bool IsStale = false);

public static class PassConditions
{
    public static IReadOnlyList<MountainPassCondition> Nearest(IEnumerable<MountainPassCondition> passes) =>
        [.. passes.OrderBy(pass => pass.Distance).Take(3)];

    /// <summary>Adds a provider's passes without replacing any previously bound contribution.</summary>
    public static void AddPassConditions(this IFeatureCollection features, IPassConditionsFeature contribution) =>
        features.Set<IPassConditionsFeature>(features.Get<IPassConditionsFeature>() is { } previous
            ? new Combined(previous, contribution)
            : contribution);

    private sealed class Combined(IPassConditionsFeature first, IPassConditionsFeature second) : IPassConditionsFeature
    {
        public async Task<PassConditionsReport?> ReadAsync(CancellationToken ct)
        {
            var earlier = await first.ReadAsync(ct);
            var later = await second.ReadAsync(ct);
            return earlier is null && later is null ? null
                : new(Nearest((earlier?.Passes ?? []).Concat(later?.Passes ?? [])))
                {
                    SetupServiceIds = [.. (earlier?.SetupServiceIds ?? []).Union(later?.SetupServiceIds ?? [], StringComparer.Ordinal)],
                };
        }
    }
}
