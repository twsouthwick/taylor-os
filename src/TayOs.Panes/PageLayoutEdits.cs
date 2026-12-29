using TayOs.Pages;

namespace TayOs.Components.Panes;

public enum PageLayoutEditKind
{
    AddRow,
    RemoveRow,
    MoveRowUp,
    MoveRowDown,
    AddColumn,
    RemoveColumn,
    MoveColumnLeft,
    MoveColumnRight,
    AddBlock,
    RemoveBlock,
    MoveBlockUp,
    MoveBlockDown,
    MoveBlockLeft,
    MoveBlockRight,
}

/// <summary>One change to a draft layout. Rows and columns are zero-based positions in the draft.</summary>
public sealed record PageLayoutEdit(PageLayoutEditKind Kind, int Row = 0, int Column = 0, string? BlockId = null);

/// <summary>
/// The draft after an edit, what to announce, and the editor element that should receive focus, or
/// <paramref name="FocusFallback"/> when that element is disabled.
/// </summary>
public sealed record PageLayoutEditResult(PageLayout Layout, string Announcement, string Focus, string? FocusFallback = null);

/// <summary>
/// Applies editor changes to a draft while keeping the layout rules: 1 to <see cref="PageLayout.MaxColumns"/> columns
/// per row, at most <see cref="PageLayout.MaxRows"/> rows and <see cref="PageLayout.MaxBlocks"/> blocks, and each block once.
/// </summary>
public static class PageLayoutEdits
{
    public const string AddRowFocus = "add-row";
    public const string HeadingFocus = "heading";
    public static string RowFocus(int row) => $"row:{row}";
    public static string RowMoveFocus(int row, bool up) => $"row:{row}:{(up ? "up" : "down")}";
    public static string ColumnFocus(int row, int column) => $"column:{row}:{column}";
    public static string ColumnMoveFocus(int row, int column, bool left) => $"column:{row}:{column}:{(left ? "left" : "right")}";
    public static string PickerFocus(int row, int column) => $"add:{row}:{column}";
    public static string BlockFocus(string blockId) => $"block:{blockId}";
    public static string BlockMoveFocus(string blockId, PageLayoutEditKind move) => $"block:{blockId}:{move}";

    public static bool CanAddRow(PageLayout layout) => layout.Rows.Count < PageLayout.MaxRows;
    public static bool CanAddBlock(PageLayout layout) => layout.BlockIds.Count() < PageLayout.MaxBlocks;

    /// <summary>Whether <paramref name="move"/> can move the placed block anywhere.</summary>
    public static bool CanMove(PageLayout layout, string blockId, PageLayoutEditKind move) =>
        Find(layout, blockId) is var (row, column, index) && move switch
        {
            PageLayoutEditKind.MoveBlockUp => index > 0 || row > 0,
            PageLayoutEditKind.MoveBlockDown => index < layout.Rows[row].Columns[column].Blocks.Count - 1 || row < layout.Rows.Count - 1,
            PageLayoutEditKind.MoveBlockLeft => column > 0,
            PageLayoutEditKind.MoveBlockRight => column < layout.Rows[row].Columns.Count - 1,
            _ => false,
        };

    /// <summary>Finds a placed block's row, column and position.</summary>
    public static (int Row, int Column, int Index)? Find(PageLayout layout, string blockId)
    {
        for (var row = 0; row < layout.Rows.Count; row++)
        {
            var columns = layout.Rows[row].Columns;
            for (var column = 0; column < columns.Count; column++)
            {
                var index = IndexOf(columns[column].Blocks, blockId);
                if (index >= 0)
                    return (row, column, index);
            }
        }
        return null;
    }

    /// <summary>Applies <paramref name="edit"/>, or returns null when it doesn't apply to <paramref name="layout"/>.</summary>
    /// <param name="title">Names a block in announcements.</param>
    public static PageLayoutEditResult? Apply(PageLayout layout, PageLayoutEdit edit, Func<string, string> title)
    {
        var rows = layout.Rows.Select(row => row.Columns.Select(column => column.Blocks.ToList()).ToList()).ToList();
        var r = edit.Row;
        var c = edit.Column;
        bool HasRow(int index) => index >= 0 && index < rows.Count;
        bool HasColumn(int row, int column) => HasRow(row) && column >= 0 && column < rows[row].Count;

        switch (edit.Kind)
        {
            case PageLayoutEditKind.AddRow when CanAddRow(layout):
                rows.Add([[]]);
                return Result($"Row {rows.Count} added.", RowFocus(rows.Count - 1));

            case PageLayoutEditKind.RemoveRow when HasRow(r):
                var removedBlocks = rows[r].Sum(column => column.Count);
                rows.RemoveAt(r);
                return Result($"Row {r + 1} removed{BlocksRemoved(removedBlocks)}.",
                    rows.Count == 0 ? AddRowFocus : RowFocus(Math.Min(r, rows.Count - 1)));

            case PageLayoutEditKind.MoveRowUp when HasRow(r) && r > 0:
                (rows[r - 1], rows[r]) = (rows[r], rows[r - 1]);
                return Result($"Row moved up. It's now row {r}.", RowMoveFocus(r - 1, up: r - 1 > 0));

            case PageLayoutEditKind.MoveRowDown when HasRow(r) && r < rows.Count - 1:
                (rows[r + 1], rows[r]) = (rows[r], rows[r + 1]);
                return Result($"Row moved down. It's now row {r + 2}.", RowMoveFocus(r + 1, up: r + 1 == rows.Count - 1));

            case PageLayoutEditKind.AddColumn when HasRow(r) && rows[r].Count < PageLayout.MaxColumns:
                rows[r].Add([]);
                return Result($"Column {rows[r].Count} added to row {r + 1}.", ColumnFocus(r, rows[r].Count - 1));

            case PageLayoutEditKind.RemoveColumn when HasColumn(r, c) && rows[r].Count > 1:
                var removedColumnBlocks = rows[r][c].Count;
                rows[r].RemoveAt(c);
                return Result($"Column {c + 1} removed from row {r + 1}{BlocksRemoved(removedColumnBlocks)}.",
                    ColumnFocus(r, Math.Min(c, rows[r].Count - 1)));

            case PageLayoutEditKind.MoveColumnLeft when HasColumn(r, c) && c > 0:
                (rows[r][c - 1], rows[r][c]) = (rows[r][c], rows[r][c - 1]);
                return Result($"Column moved left. It's now column {c} of row {r + 1}.", ColumnMoveFocus(r, c - 1, left: c - 1 > 0));

            case PageLayoutEditKind.MoveColumnRight when HasColumn(r, c) && c < rows[r].Count - 1:
                (rows[r][c + 1], rows[r][c]) = (rows[r][c], rows[r][c + 1]);
                return Result($"Column moved right. It's now column {c + 2} of row {r + 1}.",
                    ColumnMoveFocus(r, c + 1, left: c + 1 == rows[r].Count - 1));

            case PageLayoutEditKind.AddBlock when HasColumn(r, c) && edit.BlockId is { } added
                && PageLayout.IsValidBlockId(added) && !layout.Contains(added) && CanAddBlock(layout):
                rows[r][c].Add(added);
                return Result($"{title(added)} added to row {r + 1}, column {c + 1}.", BlockFocus(added));

            case PageLayoutEditKind.RemoveBlock when edit.BlockId is { } removed && Find(layout, removed) is var (row, column, index):
                var blocks = rows[row][column];
                blocks.RemoveAt(index);
                return blocks.Count > index ? Result($"{title(removed)} removed.", BlockFocus(blocks[index]))
                    : index > 0 ? Result($"{title(removed)} removed.", BlockFocus(blocks[index - 1]))
                    // The picker is disabled when every block is placed, so fall back to the column.
                    : Result($"{title(removed)} removed.", PickerFocus(row, column)) with { FocusFallback = ColumnFocus(row, column) };

            case PageLayoutEditKind.MoveBlockUp or PageLayoutEditKind.MoveBlockDown or PageLayoutEditKind.MoveBlockLeft
                or PageLayoutEditKind.MoveBlockRight when edit.BlockId is { } moved && CanMove(layout, moved, edit.Kind):
                var (from, fromColumn, at) = Find(layout, moved)!.Value;
                var source = rows[from][fromColumn];
                source.RemoveAt(at);
                var (to, toColumn, position) = edit.Kind switch
                {
                    PageLayoutEditKind.MoveBlockUp when at > 0 => (from, fromColumn, at - 1),
                    PageLayoutEditKind.MoveBlockUp => (from - 1, Math.Min(fromColumn, rows[from - 1].Count - 1), int.MaxValue),
                    PageLayoutEditKind.MoveBlockDown when at < source.Count => (from, fromColumn, at + 1),
                    PageLayoutEditKind.MoveBlockDown => (from + 1, Math.Min(fromColumn, rows[from + 1].Count - 1), 0),
                    PageLayoutEditKind.MoveBlockLeft => (from, fromColumn - 1, at),
                    _ => (from, fromColumn + 1, at),
                };
                var target = rows[to][toColumn];
                position = Math.Min(position, target.Count);
                target.Insert(position, moved);
                var next = Build();
                return new(next, $"{title(moved)} moved to row {to + 1}, column {toColumn + 1}, position {position + 1}.",
                    CanMove(next, moved, edit.Kind) ? BlockMoveFocus(moved, edit.Kind) : BlockFocus(moved));

            default:
                return null;
        }

        PageLayout Build() => new(rows.Select(row => new PageRow(row.Select(column => new PageColumn(column)))));
        PageLayoutEditResult Result(string announcement, string focus) => new(Build(), announcement, focus);
    }

    private static string BlocksRemoved(int count) => count switch
    {
        0 => "",
        1 => " with its block",
        _ => $" with its {count} blocks",
    };

    private static int IndexOf(IReadOnlyList<string> blocks, string blockId)
    {
        for (var index = 0; index < blocks.Count; index++)
        {
            if (string.Equals(blocks[index], blockId, StringComparison.Ordinal))
                return index;
        }
        return -1;
    }
}
