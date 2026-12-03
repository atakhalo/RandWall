using System;
using System.Collections.Generic;

namespace RandWall.Models;

/// <summary>单块屏幕的配置覆盖（持久化到配置文件的 screenOverrides）。</summary>
public sealed class ScreenOverride
{
    /// <summary>显示器设备路径，作为身份键。</summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>最近一次看到的显示器名称，仅用于显示器未连接时展示。</summary>
    public string? Label { get; set; }

    /// <summary>最近一次看到的分辨率，仅用于展示与排查。</summary>
    public string? LastSize { get; set; }

    /// <summary>完全跟随全局设置。</summary>
    public bool FollowGlobal { get; set; } = true;

    public WallpaperScale? Scale { get; set; }

    public bool? AspectMatch { get; set; }

    public BlockKind? BlockKind { get; set; }

    public int? BlockCount { get; set; }

    public ScreenOverride Clone() => new()
    {
        DeviceId = DeviceId,
        Label = Label,
        LastSize = LastSize,
        FollowGlobal = FollowGlobal,
        Scale = Scale,
        AspectMatch = AspectMatch,
        BlockKind = BlockKind,
        BlockCount = BlockCount,
    };
}

/// <summary>把「全局设置 + 单屏覆盖」解析后，一块屏幕实际生效的配置。</summary>
public sealed class EffectiveScreenProfile
{
    public EffectiveScreenProfile(
        MonitorInfo monitor,
        WallpaperScale scale,
        bool aspectMatch,
        BlockLayout layout,
        bool isOverridden)
    {
        Monitor = monitor;
        Scale = scale;
        AspectMatch = aspectMatch;
        Layout = layout;
        IsOverridden = isOverridden;
    }

    public MonitorInfo Monitor { get; }

    /// <summary>实际生效的缩放方式。</summary>
    public WallpaperScale Scale { get; }

    /// <summary>该屏是否启用比例匹配。</summary>
    public bool AspectMatch { get; }

    /// <summary>分块布局（未分块时是一块覆盖整屏）。</summary>
    public BlockLayout Layout { get; }

    /// <summary>该屏使用了与全局不同的覆盖。</summary>
    public bool IsOverridden { get; }

    public BlockKind BlockKind => Layout.Kind;

    /// <summary>本屏需要的图片张数。</summary>
    public int BlockCells => Layout.Count;

    public BlockOrientation CellOrientation => Layout.CellOrientation;

    /// <summary>例如「填充 · 横向匹配 · 网格 2×2」。</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string> { ScaleText(Scale) };
            if (AspectMatch)
            {
                parts.Add(CellOrientation == BlockOrientation.Portrait ? "纵向匹配" : "横向匹配");
            }

            if (Layout.Kind != BlockKind.None)
            {
                parts.Add(Layout.Summary);
            }

            return string.Join(" · ", parts);
        }
    }

    public static string ScaleText(WallpaperScale scale) => scale switch
    {
        WallpaperScale.Fit => "适应",
        WallpaperScale.Stretch => "拉伸",
        WallpaperScale.Tile => "平铺",
        WallpaperScale.Center => "居中",
        WallpaperScale.Span => "跨屏",
        _ => "填充",
    };
}
