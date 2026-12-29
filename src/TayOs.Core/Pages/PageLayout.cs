using System.Text.Json;
using System.Text.Json.Serialization;

namespace TayOs.Pages;

/// <summary>
/// A saved page arrangement: rows of up to <see cref="MaxColumns"/> equal-width columns, each holding block IDs in reading order.
/// Block IDs are opaque; a layout keeps the placement of a block that is currently unavailable.
/// </summary>
public sealed class PageLayout : IEquatable<PageLayout>
{
    public const int MaxColumns = 3;
    public const int MaxRows = 24;
    public const int MaxBlocks = 64;
    public const int MaxBlockIdLength = 128;
    public const int MaxPageIdLength = 64;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
    };

    /// <exception cref="InvalidPageLayoutException">The rows break a layout rule; see <see cref="MaxColumns"/>.</exception>
    public PageLayout(IEnumerable<PageRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Rows = rows.ToArray();
        Validate();
    }

    public static PageLayout Empty { get; } = new([]);

    public IReadOnlyList<PageRow> Rows { get; }

    /// <summary>Every placed block ID, row by row and column by column.</summary>
    public IEnumerable<string> BlockIds => Rows.SelectMany(row => row.Columns).SelectMany(column => column.Blocks);

    public bool Contains(string blockId) => BlockIds.Contains(blockId, StringComparer.Ordinal);

    /// <summary>Whether <paramref name="pageId"/> can name a page: 1 to 64 lowercase letters, digits or hyphens.</summary>
    public static bool IsValidPageId(string? pageId) =>
        !string.IsNullOrEmpty(pageId) && pageId.Length <= MaxPageIdLength
        && pageId.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');

    /// <summary>Whether <paramref name="blockId"/> can name a block: 1 to 128 ASCII letters, digits, '.', '-', '_' or ':'.</summary>
    public static bool IsValidBlockId(string? blockId) =>
        !string.IsNullOrEmpty(blockId) && blockId.Length <= MaxBlockIdLength
        && blockId.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_' or ':');

    public string ToJson() => JsonSerializer.Serialize(new LayoutDocument(Rows.Select(row =>
        new RowDocument(row.Columns.Select(column => new ColumnDocument(column.Blocks.ToArray())).ToArray())).ToArray()), JsonOptions);

    /// <summary>Reads a layout written by <see cref="ToJson"/>. Returns false for malformed or invalid content.</summary>
    public static bool TryParse(string? json, out PageLayout? layout)
    {
        layout = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            var document = JsonSerializer.Deserialize<LayoutDocument>(json, JsonOptions);
            if (document?.Rows is not { } rows
                || rows.Any(row => row?.Columns is null || row.Columns.Any(column => column?.Blocks is null)))
                return false;
            layout = new(rows.Select(row => new PageRow(row.Columns.Select(column => new PageColumn(column.Blocks)))));
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }

    public bool Equals(PageLayout? other) => other is not null && (ReferenceEquals(this, other) || Rows.SequenceEqual(other.Rows));
    public override bool Equals(object? obj) => Equals(obj as PageLayout);
    public override int GetHashCode() => Rows.Count;

    private void Validate()
    {
        if (Rows.Count > MaxRows)
            throw new InvalidPageLayoutException($"A page can have at most {MaxRows} rows.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Rows)
        {
            if (row is null)
                throw new InvalidPageLayoutException("A page row is missing.");
            if (row.Columns.Count is 0 or > MaxColumns)
                throw new InvalidPageLayoutException($"Each row needs 1 to {MaxColumns} columns.");
            foreach (var column in row.Columns)
            {
                if (column is null)
                    throw new InvalidPageLayoutException("A page column is missing.");
                foreach (var blockId in column.Blocks)
                {
                    if (!IsValidBlockId(blockId))
                        throw new InvalidPageLayoutException("A block ID is missing or isn't valid.");
                    if (!seen.Add(blockId))
                        throw new InvalidPageLayoutException($"Block {blockId} appears more than once.");
                    if (seen.Count > MaxBlocks)
                        throw new InvalidPageLayoutException($"A page can have at most {MaxBlocks} blocks.");
                }
            }
        }
    }

    private sealed record LayoutDocument(RowDocument[] Rows);
    private sealed record RowDocument(ColumnDocument[] Columns);
    private sealed record ColumnDocument(string[] Blocks);
}

/// <summary>One row of equal-width columns.</summary>
public sealed class PageRow : IEquatable<PageRow>
{
    public PageRow(IEnumerable<PageColumn> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        Columns = columns.ToArray();
    }

    public IReadOnlyList<PageColumn> Columns { get; }

    public bool Equals(PageRow? other) => other is not null && Columns.SequenceEqual(other.Columns);
    public override bool Equals(object? obj) => Equals(obj as PageRow);
    public override int GetHashCode() => Columns.Count;
}

/// <summary>One column's block IDs, top to bottom. A column can be empty while it waits for blocks.</summary>
public sealed class PageColumn : IEquatable<PageColumn>
{
    public PageColumn(IEnumerable<string> blocks)
    {
        ArgumentNullException.ThrowIfNull(blocks);
        Blocks = blocks.ToArray();
    }

    public IReadOnlyList<string> Blocks { get; }

    public bool Equals(PageColumn? other) => other is not null && Blocks.SequenceEqual(other.Blocks, StringComparer.Ordinal);
    public override bool Equals(object? obj) => Equals(obj as PageColumn);
    public override int GetHashCode() => Blocks.Count;
}

/// <summary>A layout breaks a rule: too many rows, columns or blocks, an invalid block ID, or a block placed twice.</summary>
public sealed class InvalidPageLayoutException(string message) : ArgumentException(message);
