using System;
using System.Collections.Generic;
using System.Linq;

namespace RandWall.Models;

/// <summary>一块显示器（来自 IDesktopWallpaper 的枚举结果）。</summary>
public sealed class MonitorInfo
{
    public MonitorInfo(int index, string deviceId, int left, int top, int width, int height)
    {
        Index = index;
        DeviceId = deviceId;
        Left = left;
        Top = top;
        Width = width;
        Height = height;
    }

    /// <summary>从 0 开始的序号。</summary>
    public int Index { get; }

    /// <summary>设备路径，作为 IDesktopWallpaper 的监视器标识。</summary>
    public string DeviceId { get; }

    public int Left { get; }

    public int Top { get; }

    public int Width { get; }

    public int Height { get; }

    public int Right => Left + Width;

    public int Bottom => Top + Height;

    /// <summary>是否为纵向（竖屏）。</summary>
    public bool IsPortrait => Height > Width;

    /// <summary>显示用名称：显示器 1</summary>
    public string DisplayName => $"显示器 {Index + 1}";

    public string ResolutionText => $"{Width} × {Height}";

    /// <summary>例如「横向」「纵向」「方形」。</summary>
    public string OrientationText => Width == Height ? "方形" : IsPortrait ? "纵向" : "横向";

    public override string ToString() => $"{DisplayName} ({ResolutionText})";
}

/// <summary>
/// 一次轮换产生的一组壁纸：按显示器顺序给出每块屏幕要用的图片（分块时每屏多张）。
/// </summary>
public sealed class WallpaperGroup
{
    public WallpaperGroup(
        IReadOnlyList<string[]> screenBlocks,
        int startIndex,
        int cursorAfter,
        DateTimeOffset appliedAt)
    {
        ScreenBlocks = screenBlocks;
        StartIndex = startIndex;
        CursorAfter = cursorAfter;
        AppliedAt = appliedAt;
    }

    /// <summary>每块屏幕的源图（按块的顺序）；不分块时长度为 1。</summary>
    public IReadOnlyList<string[]> ScreenBlocks { get; }

    /// <summary>生成该组时的池起始索引（用于「上一组」回溯）。</summary>
    public int StartIndex { get; }

    /// <summary>生成该组后的池游标。</summary>
    public int CursorAfter { get; }

    public DateTimeOffset AppliedAt { get; }

    /// <summary>本组用到的图片总数。</summary>
    public int TotalImages => ScreenBlocks.Sum(block => block.Length);

    /// <summary>每屏第一张（不分块时等价于每屏的壁纸），用于旧配置与提示。</summary>
    public string[] FirstPaths => ScreenBlocks
        .Select(block => block.Length > 0 ? block[0] : string.Empty)
        .ToArray();

    /// <summary>是否全部屏幕都只有一块。</summary>
    public bool IsSingleBlock => TotalImages == ScreenBlocks.Count && ScreenBlocks.All(block => block.Length <= 1);

    public bool AllFilesExist()
    {
        foreach (var block in ScreenBlocks)
        {
            foreach (var path in block)
            {
                if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
