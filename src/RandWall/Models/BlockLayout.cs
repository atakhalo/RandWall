using System;
using System.Collections.Generic;

namespace RandWall.Models;

/// <summary>屏幕上的一个像素矩形（左上角 + 尺寸）。</summary>
public readonly record struct BlockRect(int X, int Y, int Width, int Height)
{
    public bool IsPortrait => Height > Width;
}

/// <summary>
/// 一块显示器被切成若干块时的布局：块矩形、行列数与块的朝向。
/// 只做均分，块与块之间没有间隙；边界用「按比例取整」计算，保证总和精确等于屏幕尺寸。
/// </summary>
public sealed class BlockLayout
{
    public static readonly IReadOnlyList<int> SplitCountChoices = new[] { 2, 3, 4 };

    public static readonly IReadOnlyList<int> GridCountChoices = new[] { 4, 9, 16 };

    private BlockLayout(
        BlockKind kind,
        int count,
        int columns,
        int rows,
        BlockRect[] cells,
        BlockOrientation cellOrientation)
    {
        Kind = kind;
        Count = count;
        Columns = columns;
        Rows = rows;
        Cells = cells;
        CellOrientation = cellOrientation;
    }

    public BlockKind Kind { get; }

    /// <summary>块数（不分块时为 1）。</summary>
    public int Count { get; }

    public int Columns { get; }

    public int Rows { get; }

    public IReadOnlyList<BlockRect> Cells { get; }

    /// <summary>每块的朝向。分块只做均分，因此同一屏内所有块朝向一致。</summary>
    public BlockOrientation CellOrientation { get; }

    public bool IsNone => Kind == BlockKind.None;

    /// <summary>例如「网格 2×2」「切分 3 条」「不分块」。</summary>
    public string Summary => Describe(Kind, Count);

    /// <summary>不依赖屏幕尺寸的布局描述。</summary>
    public static string Describe(BlockKind kind, int count)
    {
        return kind switch
        {
            BlockKind.Split => $"切分 {ClampCount(kind, count)} 块",
            BlockKind.Grid => $"网格 {GridSide(count)}×{GridSide(count)}",
            _ => "不分块",
        };
    }

    /// <summary>网格边长：4 → 2，9 → 3，16 → 4。</summary>
    public static int GridSide(int count) => count switch
    {
        <= 4 => 2,
        <= 9 => 3,
        _ => 4,
    };

    /// <summary>某一分块方式允许的块数。</summary>
    public static IReadOnlyList<int> CountChoices(BlockKind kind) => kind switch
    {
        BlockKind.Split => SplitCountChoices,
        BlockKind.Grid => GridCountChoices,
        _ => Array.Empty<int>(),
    };

    /// <summary>把块数吸附到该分块方式允许的值（尽量保留原值）。</summary>
    public static int ClampCount(BlockKind kind, int count)
    {
        switch (kind)
        {
            case BlockKind.Split:
                return Math.Clamp(count, 2, 4);
            case BlockKind.Grid:
                return count switch
                {
                    9 => 9,
                    16 => 16,
                    _ => 4,
                };
            default:
                return 1;
        }
    }

    /// <summary>根据屏幕像素尺寸算出分块布局。</summary>
    public static BlockLayout Create(BlockKind kind, int count, int screenWidth, int screenHeight)
    {
        var width = Math.Max(1, screenWidth);
        var height = Math.Max(1, screenHeight);
        var whole = new[] { new BlockRect(0, 0, width, height) };
        var screenOrientation = width >= height ? BlockOrientation.Landscape : BlockOrientation.Portrait;

        switch (kind)
        {
            case BlockKind.Split:
                return CreateSplit(ClampCount(kind, count), width, height);

            case BlockKind.Grid:
                return CreateGrid(ClampCount(kind, count), width, height);

            default:
                return new BlockLayout(BlockKind.None, 1, 1, 1, whole, screenOrientation);
        }
    }

    private static BlockLayout CreateSplit(int count, int width, int height)
    {
        // 竖屏 → 沿高切出若干横块（竖排）；横屏（含正方形）→ 沿宽切出若干竖块（横排）
        if (height > width)
        {
            var cells = new BlockRect[count];
            for (var i = 0; i < count; i++)
            {
                var top = Edge(i, height, count);
                var bottom = Edge(i + 1, height, count);
                cells[i] = new BlockRect(0, top, width, bottom - top);
            }

            return new BlockLayout(BlockKind.Split, count, 1, count, cells, BlockOrientationOf(cells));
        }
        else
        {
            var cells = new BlockRect[count];
            for (var i = 0; i < count; i++)
            {
                var left = Edge(i, width, count);
                var right = Edge(i + 1, width, count);
                cells[i] = new BlockRect(left, 0, right - left, height);
            }

            return new BlockLayout(BlockKind.Split, count, count, 1, cells, BlockOrientationOf(cells));
        }
    }

    private static BlockLayout CreateGrid(int count, int width, int height)
    {
        var side = count <= 4 ? 2 : count <= 9 ? 3 : 4;
        var cells = new BlockRect[count];
        var index = 0;

        for (var row = 0; row < side; row++)
        {
            var top = Edge(row, height, side);
            var bottom = Edge(row + 1, height, side);
            for (var col = 0; col < side; col++)
            {
                var left = Edge(col, width, side);
                var right = Edge(col + 1, width, side);
                cells[index++] = new BlockRect(left, top, right - left, bottom - top);
            }
        }

        return new BlockLayout(BlockKind.Grid, count, side, side, cells, BlockOrientationOf(cells));
    }

    private static BlockOrientation BlockOrientationOf(IReadOnlyList<BlockRect> cells)
    {
        if (cells.Count == 0)
        {
            return BlockOrientation.Landscape;
        }

        var cell = cells[0];
        return cell.Width >= cell.Height ? BlockOrientation.Landscape : BlockOrientation.Portrait;
    }

    /// <summary>第 i 条分割线的像素位置：按比例取整，保证首尾落在 0 与 total 上。</summary>
    private static int Edge(int index, int total, int pieces)
        => (int)((long)index * total / Math.Max(1, pieces));
}
