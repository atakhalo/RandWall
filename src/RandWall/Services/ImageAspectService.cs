using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RandWall.Models;
using SkiaSharp;

namespace RandWall.Services;

/// <summary>一张图片的方向信息（宽高按显示方向修正过 EXIF 旋转）。</summary>
public sealed class ImageAspectInfo
{
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>文件大小，用于判断缓存是否仍然有效。</summary>
    public long Size { get; set; }

    /// <summary>最后写入时间（Ticks），用于判断缓存是否仍然有效。</summary>
    public long Ticks { get; set; }

    [JsonIgnore]
    public bool IsLandscape => Width > Height;

    /// <summary>接近正方形（宽高比 0.9 ~ 1.1），横竖两种用途都能接受。</summary>
    [JsonIgnore]
    public bool IsSquare => Width > 0 && Height > 0
                            && Math.Min(Width, Height) * 10L >= Math.Max(Width, Height) * 9L;

    [JsonIgnore]
    public bool IsUsable => Width > 0 && Height > 0;
}

/// <summary>
/// 图片方向索引：只读文件头拿到宽高，用于「比例匹配」按屏幕/块的方向挑图。
/// 结果缓存到 %AppData%\RandWall\aspect-cache.json，按「路径 + 大小 + 修改时间」增量更新。
/// </summary>
public sealed class ImageAspectService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly object _sync = new();
    private readonly Dictionary<string, ImageAspectInfo> _entries = new(StringComparer.OrdinalIgnoreCase);

    private bool _cacheLoaded;
    private volatile bool _ready;
    private int _running;
    private int _builtVersion;

    public ImageAspectService(string dataDirectory)
    {
        CachePath = Path.Combine(dataDirectory, "aspect-cache.json");
    }

    public string CachePath { get; }

    /// <summary>当前图片池的方向索引是否已就绪；未就绪时不做筛选。</summary>
    public bool IsReady => _ready;

    /// <summary>索引版本，每次重建完成加一，供上层判断是否需要刷新预览。</summary>
    public int Version => _builtVersion;

    /// <summary>按原文件顺序重建/增量更新方向索引。</summary>
    public async Task RefreshAsync(IReadOnlyList<string> files, CancellationToken cancellationToken = default)
    {
        if (files.Count == 0)
        {
            _ready = false;
            return;
        }

        if (Interlocked.Exchange(ref _running, 1) == 1)
        {
            // 已有任务在跑，这次跳过；下一次扫描会带上最新文件列表
            return;
        }

        _ready = false;
        try
        {
            await Task.Run(() => RefreshCore(files, cancellationToken), cancellationToken).ConfigureAwait(false);
            _ready = true;
            Interlocked.Increment(ref _builtVersion);
        }
        catch (OperationCanceledException)
        {
            // 忽略：下次再建
        }
        catch (Exception ex)
        {
            AppLog.Warn($"建立图片方向索引失败：{ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>该图片能否用于指定方向的块。索引未就绪或信息未知时一律放行。</summary>
    public bool Matches(string path, BlockOrientation orientation)
    {
        if (!_ready || string.IsNullOrEmpty(path))
        {
            return true;
        }

        ImageAspectInfo? info;
        lock (_sync)
        {
            _entries.TryGetValue(path, out info);
        }

        if (info is null || !info.IsUsable || info.IsSquare)
        {
            return true;
        }

        return orientation == BlockOrientation.Landscape ? info.IsLandscape : !info.IsLandscape;
    }

    /// <summary>统计池中能用于该方向的图片数量。</summary>
    public int CountMatching(IReadOnlyList<string> files, BlockOrientation orientation)
    {
        if (!_ready)
        {
            return files.Count;
        }

        var count = 0;
        for (var i = 0; i < files.Count; i++)
        {
            if (Matches(files[i], orientation))
            {
                count++;
            }
        }

        return count;
    }

    private void RefreshCore(IReadOnlyList<string> files, CancellationToken token)
    {
        EnsureCacheLoaded();

        var fresh = new Dictionary<string, ImageAspectInfo>(files.Count, StringComparer.OrdinalIgnoreCase);
        var changed = 0;

        for (var i = 0; i < files.Count; i++)
        {
            if ((i & 31) == 0)
            {
                token.ThrowIfCancellationRequested();
            }

            var path = files[i];
            var size = 0L;
            var ticks = 0L;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                {
                    continue;
                }

                size = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
            }
            catch (Exception)
            {
                continue;
            }

            ImageAspectInfo? entry;
            lock (_sync)
            {
                _entries.TryGetValue(path, out entry);
            }

            if (entry is null || entry.Size != size || entry.Ticks != ticks)
            {
                entry = Probe(path) ?? new ImageAspectInfo { Width = 0, Height = 0 };
                entry.Size = size;
                entry.Ticks = ticks;
                changed++;
            }

            fresh[path] = entry;
        }

        lock (_sync)
        {
            _entries.Clear();
            foreach (var pair in fresh)
            {
                _entries[pair.Key] = pair.Value;
            }
        }

        if (changed > 0 || _builtVersion == 0)
        {
            SaveCache();
        }
    }

    /// <summary>只读文件头取宽高，并按 EXIF 方向修正。</summary>
    private static ImageAspectInfo? Probe(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return null;
            }

            var info = codec.Info;
            var swap = codec.EncodedOrigin is SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom;

            return new ImageAspectInfo
            {
                Width = swap ? info.Height : info.Width,
                Height = swap ? info.Width : info.Height,
            };
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取图片尺寸失败 {path}：{ex.Message}");
            return null;
        }
    }

    private void EnsureCacheLoaded()
    {
        lock (_sync)
        {
            if (_cacheLoaded)
            {
                return;
            }

            _cacheLoaded = true;
        }

        try
        {
            if (!File.Exists(CachePath))
            {
                return;
            }

            var json = File.ReadAllText(CachePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            var loaded = JsonSerializer.Deserialize<Dictionary<string, ImageAspectInfo>>(json, JsonOptions);
            if (loaded is null)
            {
                return;
            }

            lock (_sync)
            {
                foreach (var pair in loaded)
                {
                    _entries[pair.Key] = pair.Value;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取图片方向缓存失败：{ex.Message}");
        }
    }

    private void SaveCache()
    {
        try
        {
            var dir = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            Dictionary<string, ImageAspectInfo> snapshot;
            lock (_sync)
            {
                snapshot = new Dictionary<string, ImageAspectInfo>(_entries, StringComparer.OrdinalIgnoreCase);
            }

            var json = JsonSerializer.Serialize(snapshot, JsonOptions);
            var temp = CachePath + ".tmp";
            File.WriteAllText(temp, json);
            if (File.Exists(CachePath))
            {
                File.Replace(temp, CachePath, null);
            }
            else
            {
                File.Move(temp, CachePath);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"写入图片方向缓存失败：{ex.Message}");
        }
    }
}
