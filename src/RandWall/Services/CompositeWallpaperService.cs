using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RandWall.Models;
using SkiaSharp;

namespace RandWall.Services;

/// <summary>
/// 合成壁纸：把一块屏幕上的若干块（每块一张源图）渲染成一张与该屏分辨率相同的成品图。
/// 系统只需要用「填充」把它铺满，于是每屏的缩放方式、分块与比例匹配都能独立生效。
/// 成品按内容哈希缓存到 %AppData%\RandWall\composite，内容不变时直接复用。
/// </summary>
public sealed class CompositeWallpaperService
{
    private const int JpegQuality = 92;
    private const int PreviewJpegQuality = 82;
    private const int MaxKeptFiles = 24;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);

    private readonly object _sync = new();
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public CompositeWallpaperService(string dataDirectory)
    {
        Directory = Path.Combine(dataDirectory, "composite");
    }

    /// <summary>成品与预览图的存放目录。</summary>
    public string Directory { get; }

    /// <summary>按块布局渲染成品图，返回文件路径；失败返回 null。</summary>
    public Task<string?> RenderAsync(
        MonitorInfo monitor,
        BlockLayout layout,
        WallpaperScale scale,
        IReadOnlyList<string> sources,
        CancellationToken cancellationToken = default)
    {
        var width = monitor.Width;
        var height = monitor.Height;
        if (width <= 0 || height <= 0 || sources.Count == 0)
        {
            return Task.FromResult<string?>(null);
        }

        var key = BuildKey("c", layout, scale, sources, width, height);
        return RenderCachedAsync(key, monitor, layout, scale, sources, width, height, JpegQuality, cancellationToken);
    }

    /// <summary>渲染一张缩略预览图（保持屏幕宽高比），返回文件路径；失败返回 null。</summary>
    public Task<string?> RenderPreviewAsync(
        MonitorInfo monitor,
        BlockLayout layout,
        WallpaperScale scale,
        IReadOnlyList<string> sources,
        int targetWidth = 640,
        CancellationToken cancellationToken = default)
    {
        var width = monitor.Width;
        var height = monitor.Height;
        if (width <= 0 || height <= 0 || sources.Count == 0)
        {
            return Task.FromResult<string?>(null);
        }

        var previewWidth = Math.Max(1, Math.Min(targetWidth, width));
        var previewHeight = Math.Max(1, (int)Math.Round(height * (double)previewWidth / width));
        var key = BuildKey("p", layout, scale, sources, previewWidth, previewHeight);
        return RenderCachedAsync(key, monitor, layout, scale, sources, previewWidth, previewHeight, PreviewJpegQuality, cancellationToken);
    }

    private async Task<string?> RenderCachedAsync(
        string key,
        MonitorInfo monitor,
        BlockLayout layout,
        WallpaperScale scale,
        IReadOnlyList<string> sources,
        int width,
        int height,
        int quality,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(Directory, $"{key}_{width}x{height}.jpg");
        if (File.Exists(path) && new FileInfo(path).Length > 0)
        {
            return path;
        }

        try
        {
            var ok = await Task.Run(
                () => RenderCore(monitor, layout, scale, sources, path, width, height, quality, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            if (!ok)
            {
                return null;
            }

            Cleanup();
            return path;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"合成壁纸失败（{monitor.DisplayName}）：{ex.Message}");
            return null;
        }
    }

    private bool RenderCore(
        MonitorInfo monitor,
        BlockLayout layout,
        WallpaperScale scale,
        IReadOnlyList<string> sources,
        string path,
        int width,
        int height,
        int quality,
        CancellationToken cancellationToken)
    {
        var cells = layout.Cells;
        if (cells.Count == 0)
        {
            return false;
        }

        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
        if (surface is null)
        {
            return false;
        }

        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Black);

        // 预览图比屏幕小：块矩形也要按比例缩放，否则只会看到第一块的一部分
        var sourceWidth = Math.Max(1, monitor.Width);
        var sourceHeight = Math.Max(1, monitor.Height);
        var scaleX = width / (double)sourceWidth;
        var scaleY = height / (double)sourceHeight;
        var scaled = width != sourceWidth || height != sourceHeight;

        for (var i = 0; i < cells.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var source = SourceAt(sources, i);
            if (string.IsNullOrEmpty(source))
            {
                continue;
            }

            var cell = scaled ? ScaleRect(cells[i], scaleX, scaleY) : cells[i];
            if (cell.Width <= 0 || cell.Height <= 0)
            {
                continue;
            }

            using var bitmap = DecodeForCell(source, cell.Width, cell.Height);
            if (bitmap is null)
            {
                continue;
            }

            DrawBlock(canvas, bitmap, cell, scale);
        }

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        if (data is null)
        {
            return false;
        }

        System.IO.Directory.CreateDirectory(Directory);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
        {
            data.SaveTo(stream);
        }

        File.Move(temp, path, overwrite: true);
        return true;
    }

    private static string SourceAt(IReadOnlyList<string> sources, int index)
    {
        if (sources.Count == 0)
        {
            return string.Empty;
        }

        return sources[index < sources.Count ? index : sources.Count - 1];
    }

    /// <summary>把块矩形按比例缩放到目标画布；用「边界统一取整」保证相邻块不重叠也不留缝。</summary>
    private static BlockRect ScaleRect(BlockRect cell, double scaleX, double scaleY)
    {
        var left = (int)Math.Round(cell.X * scaleX);
        var top = (int)Math.Round(cell.Y * scaleY);
        var right = (int)Math.Round((cell.X + cell.Width) * scaleX);
        var bottom = (int)Math.Round((cell.Y + cell.Height) * scaleY);

        return new BlockRect(left, top, Math.Max(1, right - left), Math.Max(1, bottom - top));
    }

    /// <summary>按目标块尺寸解码（尽量不放大原图），并按 EXIF 方向修正。</summary>
    private static SKBitmap? DecodeForCell(string path, int targetWidth, int targetHeight)
    {
        SKBitmap? decoded = null;
        SKEncodedOrigin origin = SKEncodedOrigin.TopLeft;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var codec = SKCodec.Create(stream);
            if (codec is null)
            {
                return null;
            }

            origin = codec.EncodedOrigin;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
            {
                return null;
            }

            var factor = Math.Max(
                targetWidth / (float)info.Width,
                targetHeight / (float)info.Height);

            var size = factor >= 0.999f
                ? new SKSizeI(info.Width, info.Height)
                : codec.GetScaledDimensions(factor);

            if (size.Width <= 0 || size.Height <= 0)
            {
                size = new SKSizeI(info.Width, info.Height);
            }

            var target = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            decoded = SKBitmap.Decode(codec, target) ?? SKBitmap.Decode(path);
            if (decoded is null)
            {
                return null;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"合成时解码失败 {path}：{ex.Message}");
            decoded?.Dispose();
            return null;
        }

        return ApplyOrigin(decoded, origin);
    }

    /// <summary>按 EXIF 方向把位图摆正（返回的位图归调用方释放；无旋转时原样返回）。</summary>
    private static SKBitmap ApplyOrigin(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft)
        {
            return source;
        }

        var swap = origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;

        var width = swap ? source.Height : source.Width;
        var height = swap ? source.Width : source.Height;

        var target = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.Black);
        canvas.Translate(width / 2f, height / 2f);

        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.RotateDegrees(90);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.RotateDegrees(90);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(source, -source.Width / 2f, -source.Height / 2f);
        source.Dispose();
        return target;
    }

    /// <summary>把一张图按指定缩放方式画进一个块。</summary>
    private static void DrawBlock(SKCanvas canvas, SKBitmap bitmap, BlockRect cell, WallpaperScale scale)
    {
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return;
        }

        var dest = SKRect.Create(cell.X, cell.Y, cell.Width, cell.Height);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            FilterQuality = SKFilterQuality.High,
        };

        canvas.Save();
        canvas.ClipRect(dest);

        var iw = (float)bitmap.Width;
        var ih = (float)bitmap.Height;

        switch (scale)
        {
            case WallpaperScale.Stretch:
                canvas.DrawBitmap(bitmap, SKRect.Create(0, 0, iw, ih), dest, paint);
                break;

            case WallpaperScale.Center:
                canvas.DrawBitmap(
                    bitmap,
                    cell.X + (cell.Width - iw) / 2f,
                    cell.Y + (cell.Height - ih) / 2f);
                break;

            case WallpaperScale.Tile:
                DrawTiled(canvas, bitmap, cell, paint);
                break;

            default:
            {
                // 填充（默认）/ 适应 / 跨屏（块内退化为填充）
                var fit = scale == WallpaperScale.Fit;
                var ratio = fit
                    ? Math.Min(cell.Width / iw, cell.Height / ih)
                    : Math.Max(cell.Width / iw, cell.Height / ih);

                var w = iw * ratio;
                var h = ih * ratio;
                var target = SKRect.Create(
                    cell.X + (cell.Width - w) / 2f,
                    cell.Y + (cell.Height - h) / 2f,
                    w,
                    h);

                canvas.DrawBitmap(bitmap, SKRect.Create(0, 0, iw, ih), target, paint);
                break;
            }
        }

        canvas.Restore();
    }

    private static void DrawTiled(SKCanvas canvas, SKBitmap bitmap, BlockRect cell, SKPaint paint)
    {
        var iw = bitmap.Width;
        var ih = bitmap.Height;
        if (iw <= 0 || ih <= 0)
        {
            return;
        }

        var columns = (int)Math.Ceiling(cell.Width / (double)iw);
        var rows = (int)Math.Ceiling(cell.Height / (double)ih);
        if ((long)columns * rows > 1024)
        {
            // 图片远小于块（例如小图标）时不值得逐张平铺，退化为填充
            var ratio = Math.Max(cell.Width / (float)iw, cell.Height / (float)ih);
            var rect = SKRect.Create(
                cell.X + (cell.Width - iw * ratio) / 2f,
                cell.Y + (cell.Height - ih * ratio) / 2f,
                iw * ratio,
                ih * ratio);
            canvas.DrawBitmap(bitmap, SKRect.Create(0, 0, iw, ih), rect, paint);
            return;
        }

        var source = SKRect.Create(0, 0, iw, ih);
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                var target = SKRect.Create(cell.X + column * iw, cell.Y + row * ih, iw, ih);
                canvas.DrawBitmap(bitmap, source, target, paint);
            }
        }
    }

    /// <summary>按内容生成缓存键：源图路径 + 文件时间戳 + 布局 + 缩放方式 + 目标尺寸。</summary>
    private static string BuildKey(
        string prefix,
        BlockLayout layout,
        WallpaperScale scale,
        IReadOnlyList<string> sources,
        int width,
        int height)
    {
        var builder = new StringBuilder(256);
        builder.Append(prefix)
            .Append('|').Append((int)scale)
            .Append('|').Append((int)layout.Kind)
            .Append('|').Append(layout.Count)
            .Append('|').Append(width).Append('x').Append(height);

        foreach (var source in sources)
        {
            builder.Append('|').Append(source);
            try
            {
                var info = new FileInfo(source);
                builder.Append('#').Append(info.Exists ? info.Length : 0)
                    .Append('@').Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0);
            }
            catch (Exception)
            {
                builder.Append("#0@0");
            }
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    /// <summary>清理旧成品：只保留最近使用的一批，避免磁盘无限增长。</summary>
    private void Cleanup()
    {
        lock (_sync)
        {
            if (DateTimeOffset.Now - _lastCleanup < CleanupInterval)
            {
                return;
            }

            _lastCleanup = DateTimeOffset.Now;
        }

        try
        {
            if (!System.IO.Directory.Exists(Directory))
            {
                return;
            }

            var files = new DirectoryInfo(Directory).GetFiles("*.jpg");
            if (files.Length <= MaxKeptFiles)
            {
                return;
            }

            Array.Sort(files, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (var i = MaxKeptFiles; i < files.Length; i++)
            {
                try
                {
                    files[i].Delete();
                }
                catch (Exception)
                {
                    // 文件可能正被系统占用，下次再删
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"清理合成缓存失败：{ex.Message}");
        }
    }
}
