namespace RandWall.Models;

/// <summary>播放顺序。</summary>
public enum PlaybackMode
{
    /// <summary>按文件顺序依次轮换。</summary>
    Sequential,

    /// <summary>随机打乱轮换（一个周期内不重复）。</summary>
    Random,
}

/// <summary>多显示器时的分配方式。</summary>
public enum MultiMonitorMode
{
    /// <summary>每块屏幕各自显示不同壁纸。</summary>
    PerMonitor,

    /// <summary>所有屏幕显示同一张壁纸。</summary>
    SameOnAll,
}

/// <summary>壁纸缩放方式（对应系统 DESKTOP_WALLPAPER_POSITION）。</summary>
public enum WallpaperScale
{
    Fill = 0,
    Fit = 1,
    Stretch = 2,
    Tile = 3,
    Center = 4,
    Span = 5,
}

/// <summary>屏幕分块方式。</summary>
public enum BlockKind
{
    /// <summary>不分块：整块屏幕显示一张壁纸。</summary>
    None,

    /// <summary>切分：竖屏切成横向条带，横屏切成纵向条带。</summary>
    Split,

    /// <summary>网格：保持屏幕方向，按 2×2 / 3×3 / 4×4 排布。</summary>
    Grid,
}

/// <summary>块的朝向，用于「比例匹配」挑选图片。</summary>
public enum BlockOrientation
{
    /// <summary>横向：宽大于高。</summary>
    Landscape,

    /// <summary>纵向：高大于宽。</summary>
    Portrait,
}
