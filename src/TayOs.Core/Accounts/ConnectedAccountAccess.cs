using System.Collections.Immutable;

namespace TayOs.Accounts;

/// <summary>The stable, ordinal access area IDs recorded on a connection.</summary>
public readonly struct ConnectedAccountAccess : IEquatable<ConnectedAccountAccess>
{
    private readonly ImmutableArray<string> _ids;

    public ConnectedAccountAccess(params IEnumerable<string> ids) =>
        _ids = [.. ids.Where(AccountAccessDefinition.IsValidId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    public ImmutableArray<string> Ids => _ids.IsDefault ? [] : _ids;
    public static ConnectedAccountAccess None => default;
    public bool Contains(string id) => Ids.Contains(id, StringComparer.Ordinal);
    public bool Contains(ConnectedAccountAccess access) => access.Ids.All(Contains);
    public bool IsEmpty => Ids.IsEmpty;

    public ConnectedAccountAccess Except(ConnectedAccountAccess other) => new(Ids.Where(id => !other.Contains(id)));

    public static ConnectedAccountAccess operator |(ConnectedAccountAccess left, ConnectedAccountAccess right) =>
        new(left.Ids.Concat(right.Ids));

    public static ConnectedAccountAccess operator &(ConnectedAccountAccess left, ConnectedAccountAccess right) =>
        new(left.Ids.Where(right.Contains));

    public bool Equals(ConnectedAccountAccess other) => Ids.AsSpan().SequenceEqual(other.Ids.AsSpan());
    public override bool Equals(object? obj) => obj is ConnectedAccountAccess other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var id in Ids)
            hash.Add(id, StringComparer.Ordinal);
        return hash.ToHashCode();
    }

    public static bool operator ==(ConnectedAccountAccess left, ConnectedAccountAccess right) => left.Equals(right);
    public static bool operator !=(ConnectedAccountAccess left, ConnectedAccountAccess right) => !left.Equals(right);
}

/// <summary>An access choice owned by a module or provider. IDs are persisted and must not be renamed or reused.</summary>
public sealed record AccountAccessDefinition(string Id, string Label, string Help)
{
    public string? WriteId { get; init; }
    public string? GroupLabel { get; init; }
    public string? ChoiceLabel { get; init; }
    public string? SummaryLabel { get; init; }
    public bool SelectedByDefault { get; init; } = true;

    public static bool IsValidId(string? id) =>
        id is { Length: > 0 and <= 64 } && char.IsAsciiLetterLower(id[0])
        && id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '.' or '-' or '_');
}
