using System;
using System.Collections.Generic;
using System.Linq;
using RandWall.Models;

namespace RandWall.Services;

/// <summary>把全局屏幕设置与单屏覆盖合并为每屏实际生效的配置。</summary>
public static class ScreenLayoutResolver
{
    /// <summary>解析每块屏幕的生效配置。显示器顺序与传入顺序一致。</summary>
    public static IReadOnlyList<EffectiveScreenProfile> Resolve(
        IReadOnlyList<MonitorInfo> monitors,
        AppSettings settings)
    {
        var result = new List<EffectiveScreenProfile>(monitors.Count);
        var ignoreOverrides = settings.MonitorMode == MultiMonitorMode.SameOnAll;

        foreach (var monitor in monitors)
        {
            var scale = settings.Scale;
            var aspectMatch = settings.AspectMatch;
            var blockMode = settings.BlockMode;
            var blockCount = settings.BlockCount;
            var overridden = false;

            if (!ignoreOverrides && FindOverride(settings, monitor.DeviceId) is { FollowGlobal: false } custom)
            {
                overridden = true;
                if (custom.Scale is { } customScale)
                {
                    scale = customScale;
                }

                if (custom.AspectMatch is { } customAspect)
                {
                    aspectMatch = customAspect;
                }

                if (custom.BlockKind is { } customKind)
                {
                    blockMode = customKind;
                    blockCount = BlockLayout.ClampCount(customKind, custom.BlockCount ?? 1);
                }
                else if (custom.BlockCount is { } customCount)
                {
                    // 只覆盖了块数（分块方式仍跟随全局）
                    blockCount = BlockLayout.ClampCount(blockMode, customCount);
                }
            }

            // 分块与「跨屏」互斥：分块是把每屏切开放多张图，跨屏是把所有屏拼成一张图。
            if (blockMode != BlockKind.None && scale == WallpaperScale.Span)
            {
                scale = WallpaperScale.Fill;
            }

            blockCount = BlockLayout.ClampCount(blockMode, blockCount);
            var layout = BlockLayout.Create(blockMode, blockCount, monitor.Width, monitor.Height);
            result.Add(new EffectiveScreenProfile(monitor, scale, aspectMatch, layout, overridden));
        }

        return result;
    }

    /// <summary>是否需要走「合成」路径（逐屏渲染成品图）。</summary>
    public static bool NeedComposite(IReadOnlyList<EffectiveScreenProfile> profiles, AppSettings settings)
    {
        foreach (var profile in profiles)
        {
            if (profile.BlockKind != BlockKind.None || profile.Scale != settings.Scale)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>查找某块显示器的覆盖配置。</summary>
    public static ScreenOverride? FindOverride(AppSettings settings, string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId))
        {
            return null;
        }

        foreach (var item in settings.ScreenOverrides)
        {
            if (string.Equals(item.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return item;
            }
        }

        return null;
    }

    /// <summary>取得（必要时创建）某块显示器的覆盖配置，并刷新展示信息。</summary>
    public static ScreenOverride EnsureOverride(AppSettings settings, MonitorInfo monitor)
    {
        var item = FindOverride(settings, monitor.DeviceId);
        if (item is null)
        {
            item = new ScreenOverride { DeviceId = monitor.DeviceId };
            settings.ScreenOverrides.Add(item);
        }

        item.Label = monitor.DisplayName;
        item.LastSize = monitor.ResolutionText;
        return item;
    }

    /// <summary>每块屏幕需要的图片数量（「全部相同」时按最大块数）。</summary>
    public static int RequiredImageCount(IReadOnlyList<EffectiveScreenProfile> profiles, AppSettings settings)
    {
        if (profiles.Count == 0)
        {
            return 1;
        }

        if (settings.MonitorMode == MultiMonitorMode.SameOnAll)
        {
            return Math.Max(1, profiles.Max(p => p.BlockCells));
        }

        return Math.Max(1, profiles.Sum(p => p.BlockCells));
    }
}
