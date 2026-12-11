using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using RandWall.Models;

namespace RandWall.Services;

/// <summary>
/// 轮换引擎：维护壁纸池游标、随机袋、历史记录与定时器。
/// 所有成员应在 UI 线程调用，事件也在 UI 线程触发。
/// </summary>
public sealed class PlaybackEngine : IDisposable
{
    private const int MaxHistory = 64;

    private readonly DesktopWallpaperService _wallpaper;
    private readonly WallpaperLibrary _library;
    private readonly AppSettings _settings;
    private readonly CompositeWallpaperService _composer;
    private readonly ImageAspectService _aspects;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _switchGate = new(1, 1);
    private readonly List<WallpaperGroup> _history = new();
    private readonly Random _random = new();
    private readonly List<string> _bag = new();

    private int _bagPos;
    private int _cursor;
    private DateTimeOffset _nextDue;
    private DateTimeOffset _periodStart;
    private TimeSpan _periodLength;
    private TimeSpan _pausedRemaining = TimeSpan.Zero;
    private bool _paused;
    private bool _disposed;
    private string? _lastError;
    private string? _hint;
    private string? _lastPickedPath;
    private string? _aspectHint;
    private IReadOnlyList<MonitorInfo> _monitors = Array.Empty<MonitorInfo>();
    private IReadOnlyList<EffectiveScreenProfile> _profiles = Array.Empty<EffectiveScreenProfile>();
    private bool _needComposite;
    private string[] _displayedPaths = Array.Empty<string>();

    private WallpaperGroup? _nextPreview;
    private bool _nextPreviewValid;
    private (int Cursor, int BagPos, string[] Bag) _nextPreviewAfterState;

    public PlaybackEngine(
        DesktopWallpaperService wallpaper,
        WallpaperLibrary library,
        AppSettings settings,
        CompositeWallpaperService composer,
        ImageAspectService aspects)
    {
        _wallpaper = wallpaper;
        _library = library;
        _settings = settings;
        _composer = composer;
        _aspects = aspects;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += OnTimerTick;
    }

    /// <summary>状态（暂停、错误、历史等）变化。</summary>
    public event EventHandler? Changed;

    /// <summary>每秒一次的计时脉冲，用于刷新倒计时。</summary>
    public event EventHandler? Tick;

    /// <summary>新的一组壁纸已经确定（随后会分帧应用）。</summary>
    public event EventHandler<WallpaperGroup>? GroupApplied;

    public WallpaperLibrary Library => _library;

    public IReadOnlyList<MonitorInfo> Monitors => _monitors;

    /// <summary>每块屏幕解析后的生效配置。</summary>
    public IReadOnlyList<EffectiveScreenProfile> ScreenProfiles => _profiles;

    /// <summary>当前是否走离屏合成（分块或单屏自定义缩放）。</summary>
    public bool UsesComposite => _needComposite;

    /// <summary>每块显示器当前（或正在应用）的壁纸路径；合成模式下是成品图。</summary>
    public IReadOnlyList<string> DisplayedPaths => _displayedPaths;

    public WallpaperGroup? CurrentGroup => _history.Count > 0 ? _history[^1] : null;

    public WallpaperGroup? PreviousGroup => _history.Count >= 2 ? _history[^2] : null;

    public IReadOnlyList<WallpaperGroup> History => _history;

    public bool IsPaused => _paused;

    public bool HasContent => _library.Files.Count > 0;

    public int PoolCount => _library.Files.Count;

    public int Cursor => _cursor;

    public string? LastError => _lastError;

    /// <summary>引导性提示（例如还没有添加文件夹），不是错误。</summary>
    public string? Hint => _hint;

    /// <summary>比例匹配相关的提示（例如池中没有对应方向的图片）。</summary>
    public string? AspectHint => _aspectHint;

    public TimeSpan Interval => TimeSpan.FromSeconds(
        Math.Clamp(_settings.IntervalSeconds, SettingsService.MinIntervalSeconds, SettingsService.MaxIntervalSeconds));

    public TimeSpan Remaining
    {
        get
        {
            if (_paused)
            {
                return _pausedRemaining;
            }

            var remaining = _nextDue - DateTimeOffset.Now;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public double Progress
    {
        get
        {
            // 整点基准下实际周期可能短于名义间隔（例如 24 分 → 30 分只有 6 分钟），
            // 进度按本周期实际长度计算，避免一开始就显示 40%。
            var total = _periodLength.TotalSeconds;
            if (total <= 0)
            {
                total = Interval.TotalSeconds;
            }

            if (total <= 0)
            {
                return 0;
            }

            var ratio = 1 - (Remaining.TotalSeconds / total);
            return Math.Clamp(ratio, 0, 1);
        }
    }

    /// <summary>预览下一组（不改变播放状态，结果会被缓存）。</summary>
    public WallpaperGroup? PeekNextGroup()
    {
        if (_disposed || _library.Files.Count == 0)
        {
            return null;
        }

        if (_nextPreviewValid)
        {
            return _nextPreview;
        }

        var before = SnapshotState();
        try
        {
            _nextPreview = BuildGroup();
            _nextPreviewAfterState = SnapshotState();
        }
        finally
        {
            RestoreState(before);
        }

        _nextPreviewValid = _nextPreview is not null;
        return _nextPreview;
    }

    /// <summary>
    /// 随机模式下重新抽取下一组：把当前预览的候选组放弃，从它之后的状态再抽一组。
    /// 下一次真正切换会使用重抽后的结果；连续重抽会沿随机袋继续往后走。
    /// </summary>
    public WallpaperGroup? RerollNextGroup()
    {
        if (_disposed || _library.Files.Count == 0)
        {
            return null;
        }

        if (_settings.Mode != PlaybackMode.Random)
        {
            return PeekNextGroup();
        }

        // 已有预览时，先把引擎状态推进到「这一组已经切换过」，再抽下一组
        if (_nextPreviewValid && _nextPreview is not null)
        {
            RestoreState(_nextPreviewAfterState);
            InvalidateNextPreview();
        }

        var before = SnapshotState();
        try
        {
            _nextPreview = BuildGroup();
            _nextPreviewAfterState = SnapshotState();
        }
        finally
        {
            RestoreState(before);
        }

        _nextPreviewValid = _nextPreview is not null;
        return _nextPreview;
    }

    /// <summary>启动流程：扫描壁纸、恢复上次状态或立即应用一组。</summary>
    public async Task StartAsync(bool restoreLastGroup)
    {
        // 调用方通常在启动时已经扫描过一次（并等比例匹配索引就绪），这里复用缓存
        await RefreshLibraryAsync(force: false).ConfigureAwait(true);
        _cursor = Math.Clamp(_settings.Cursor, 0, Math.Max(0, _library.Files.Count - 1));
        await RefreshMonitorsAsync().ConfigureAwait(true);

        if (_settings.StartPaused)
        {
            _paused = true;
            var now = DateTimeOffset.Now;
            _nextDue = ComputeNextDue(now);
            _periodStart = now;
            _periodLength = _nextDue - now;
            _pausedRemaining = _periodLength;
        }
        else if (restoreLastGroup && TryRestoreLastGroup())
        {
            // 合成模式下成品图需要重新生成，启动时得真正应用一次
            if (_needComposite && CurrentGroup is not null)
            {
                await ApplyGroupAsync(CurrentGroup).ConfigureAwait(true);
            }

            ScheduleNext();
        }
        else
        {
            await ApplyNextAsync().ConfigureAwait(true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        Tick?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>重新扫描壁纸文件夹。</summary>
    public async Task<LibraryScanResult> RefreshLibraryAsync(bool force)
    {
        var result = await _library.ScanAsync(_settings.Folders, _settings.IncludeSubfolders, force)
            .ConfigureAwait(true);

        if (_library.Files.Count == 0)
        {
            _hint = _settings.Folders.Count == 0
                ? "还没有添加壁纸文件夹"
                : "所选文件夹中没有找到图片";
        }
        else
        {
            _hint = null;
        }

        InvalidateNextPreview();
        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    /// <summary>壁纸池变化后清空历史与随机袋，避免引用已失效文件。</summary>
    public void ResetPlaybackState()
    {
        _history.Clear();
        _bag.Clear();
        _bagPos = 0;
        _cursor = Math.Clamp(_cursor, 0, Math.Max(0, _library.Files.Count - 1));
        _displayedPaths = Array.Empty<string>();
        InvalidateNextPreview();
    }

    public async Task ApplyNextAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!await _switchGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await ApplyNextCoreAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            AppLog.Error("切换壁纸时发生异常", ex);
            ScheduleNext();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private async Task ApplyNextCoreAsync()
    {
        if (_library.Files.Count == 0)
        {
            _hint = _settings.Folders.Count == 0
                ? "还没有添加壁纸文件夹"
                : "壁纸池为空，请检查文件夹";
            _lastError = null;
            ScheduleNext();
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        var group = TakeNextGroup();
        if (group is null)
        {
            _hint = "没有找到可用的图片文件";
            ScheduleNext();
            Changed?.Invoke(this, EventArgs.Empty);
            return;
        }

        await CommitGroupAsync(group).ConfigureAwait(true);
    }

    /// <summary>
    /// 按当前屏幕设置增量刷新当前组：保留仍然符合要求的图片（存在的、方向匹配的），
    /// 只补齐新增的块、替换不合适的那几张。例如「切分 3」改成「切分 4」时，原来的 3 张保留，只补 1 张。
    /// </summary>
    public async Task RefreshCurrentAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!await _switchGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await RefreshMonitorsAsync().ConfigureAwait(true);

            var current = CurrentGroup;
            if (current is null || _library.Files.Count == 0)
            {
                await ApplyNextCoreAsync().ConfigureAwait(true);
                return;
            }

            var rebuilt = RebuildGroup(current);
            if (rebuilt is null)
            {
                await ApplyNextCoreAsync().ConfigureAwait(true);
                return;
            }

            // 刷新不计入历史：直接替换当前组，「上一组」仍然是更早的那一组
            _history[^1] = rebuilt;
            _settings.Cursor = _cursor;
            _lastError = null;
            _hint = null;
            InvalidateNextPreview();

            GroupApplied?.Invoke(this, rebuilt);
            await ApplyGroupAsync(rebuilt).ConfigureAwait(true);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            AppLog.Error("刷新当前壁纸失败", ex);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    public async Task ApplyPreviousAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (!await _switchGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            if (_history.Count < 2)
            {
                _hint = "已经是第一组了";
                Changed?.Invoke(this, EventArgs.Empty);
                return;
            }

            var target = _history[^2];
            _history.RemoveAt(_history.Count - 1);
            _cursor = target.CursorAfter;
            _settings.Cursor = _cursor;
            _lastError = null;
            InvalidateNextPreview();

            ScheduleNext();
            GroupApplied?.Invoke(this, target);
            await ApplyGroupAsync(target).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            AppLog.Error("切换到上一组时发生异常", ex);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    /// <summary>用当前组重新应用到新布局（多屏模式 / 缩放 / 分块改变时调用）。</summary>
    public async Task ReapplyCurrentAsync()
    {
        if (_disposed)
        {
            return;
        }

        var current = CurrentGroup;
        if (current is null)
        {
            return;
        }

        if (!await _switchGate.WaitAsync(0).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await ApplyGroupAsync(current).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("重新应用当前壁纸失败", ex);
        }
        finally
        {
            _switchGate.Release();
        }
    }

    public void Pause()
    {
        if (_paused)
        {
            return;
        }

        _pausedRemaining = Remaining;
        if (_pausedRemaining <= TimeSpan.Zero)
        {
            var now = DateTimeOffset.Now;
            _nextDue = ComputeNextDue(now);
            _periodStart = now;
            _periodLength = _nextDue - now;
            _pausedRemaining = _periodLength;
        }

        _paused = true;
        _timer.Stop();
        Changed?.Invoke(this, EventArgs.Empty);
        Tick?.Invoke(this, EventArgs.Empty);
    }

    public void Resume()
    {
        if (!_paused)
        {
            return;
        }

        _paused = false;
        var now = DateTimeOffset.Now;

        if (_settings.AlignToClock)
        {
            // 整点基准：继续后重新对齐到下一个整点，不保留暂停前的剩余时间
            _periodStart = now;
            _nextDue = ComputeNextDue(now);
            _periodLength = _nextDue - now;
        }
        else
        {
            var remaining = _pausedRemaining > TimeSpan.Zero ? _pausedRemaining : Interval;
            _nextDue = now + remaining;
            _periodStart = now - (Interval - remaining);
            _periodLength = Interval;
        }

        _timer.Start();
        Changed?.Invoke(this, EventArgs.Empty);
        Tick?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePause()
    {
        if (_paused)
        {
            Resume();
        }
        else
        {
            Pause();
        }
    }

    /// <summary>间隔或模式改变后刷新计时。</summary>
    public void OnSettingsChanged()
    {
        var now = DateTimeOffset.Now;
        _periodStart = now;
        _nextDue = ComputeNextDue(now);
        _periodLength = _nextDue - now;

        if (_paused)
        {
            _pausedRemaining = _periodLength;
        }

        InvalidateNextPreview();
        Tick?.Invoke(this, EventArgs.Empty);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>屏幕设置（多屏模式 / 缩放 / 比例匹配 / 分块 / 单屏覆盖）改变后重新解析。
    /// 不自动重新应用：由「刷新壁纸」或下一次自动切换生效，避免用旧的取图结果套新设置。</summary>
    public void OnScreenSettingsChanged()
    {
        ResolveProfiles();
        InvalidateNextPreview();
        _aspectHint = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>比例匹配索引建好后调用：让「下一组」预览按新索引重算。</summary>
    public void OnAspectIndexReady()
    {
        InvalidateNextPreview();
        _aspectHint = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>同步刷新显示器列表（内部会枚举 COM，供已在线程内的调用方使用）。</summary>
    public void RefreshMonitors()
    {
        _monitors = EnumerateMonitors();
        ResolveProfiles();
    }

    /// <summary>在后台枚举显示器，然后回到调用线程解析屏幕配置。</summary>
    public async Task RefreshMonitorsAsync()
    {
        _monitors = await Task.Run(EnumerateMonitors).ConfigureAwait(true);
        ResolveProfiles();
    }

    private IReadOnlyList<MonitorInfo> EnumerateMonitors()
    {
        try
        {
            return _wallpaper.GetMonitors();
        }
        catch (Exception ex)
        {
            AppLog.Error("刷新显示器列表失败", ex);
            return Array.Empty<MonitorInfo>();
        }
    }

    private void ResolveProfiles()
    {
        _profiles = ScreenLayoutResolver.Resolve(_monitors, _settings);
        _needComposite = ScreenLayoutResolver.NeedComposite(_profiles, _settings);
    }

    private async Task CommitGroupAsync(WallpaperGroup group)
    {
        PushHistory(group);
        _settings.Cursor = _cursor;
        _lastError = null;
        _hint = null;
        InvalidateNextPreview();

        ScheduleNext();
        GroupApplied?.Invoke(this, group);
        await ApplyGroupAsync(group).ConfigureAwait(true);
    }

    private async Task ApplyGroupAsync(WallpaperGroup group)
    {
        // 显示器枚举走 COM，放到后台线程，避免阻塞 UI
        await RefreshMonitorsAsync().ConfigureAwait(true);

        if (_needComposite && _profiles.Count > 0)
        {
            await ApplyCompositeAsync(group).ConfigureAwait(true);
            return;
        }

        var target = BuildTargetPaths(group, _monitors.Count);
        _displayedPaths = target;
        Changed?.Invoke(this, EventArgs.Empty);

        var (ok, error) = await Task.Run(() =>
        {
            var success = _wallpaper.Apply(target, _settings.MonitorMode, _settings.Scale, out var err);
            return (success, err);
        }).ConfigureAwait(true);

        if (!ok)
        {
            _lastError = error ?? "设置壁纸失败";
            AppLog.Warn(_lastError);
        }
        else
        {
            _lastError = null;
            _lastPickedPath = target.Length > 0 ? target[^1] : _lastPickedPath;
            await SyncSystemDefaultWallpaperAsync(group, target).ConfigureAwait(true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>逐屏合成成品图后用「填充」铺满：每屏的缩放 / 分块 / 比例匹配因此可以独立生效。</summary>
    private async Task ApplyCompositeAsync(WallpaperGroup group)
    {
        var profiles = _profiles;
        var targets = new string[profiles.Count];
        var fallbackUsed = false;

        for (var i = 0; i < profiles.Count; i++)
        {
            var sources = BlockSourcesAt(group, i);
            var monitor = profiles[i].Monitor;

            var composed = sources.Count == 0
                ? null
                : await _composer.RenderAsync(monitor, profiles[i].Layout, profiles[i].Scale, sources)
                    .ConfigureAwait(true);

            if (string.IsNullOrEmpty(composed))
            {
                fallbackUsed = true;
                targets[i] = sources.Count > 0 ? sources[0] : string.Empty;
            }
            else
            {
                targets[i] = composed!;
            }
        }

        _displayedPaths = targets;
        Changed?.Invoke(this, EventArgs.Empty);

        var (ok, error) = await Task.Run(() =>
        {
            var success = _wallpaper.Apply(targets, MultiMonitorMode.PerMonitor, WallpaperScale.Fill, out var err);
            return (success, err);
        }).ConfigureAwait(true);

        if (!ok)
        {
            _lastError = error ?? "设置壁纸失败";
            AppLog.Warn(_lastError);
        }
        else
        {
            _lastError = fallbackUsed ? "部分屏幕合成失败，已回退为单张壁纸" : null;
            var lastBlock = group.ScreenBlocks.Count > 0 ? group.ScreenBlocks[^1] : Array.Empty<string>();
            _lastPickedPath = lastBlock.Length > 0 ? lastBlock[^1] : _lastPickedPath;
            await SyncSystemDefaultWallpaperAsync(group, targets).ConfigureAwait(true);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 把系统「统一壁纸」缓存更新为主显示器当前这一张，供读取该缓存的组件使用
    /// （典型是 Windows Terminal 的 backgroundImage=desktopWallpaper）。
    /// 只替换缓存文件、不改桌面壁纸本身，因此逐屏布局不受影响。
    /// 非 JPEG/PNG 的源图（如库里的 webp）会先渲染成 JPEG，避免终端解码不了。
    /// </summary>
    private async Task SyncSystemDefaultWallpaperAsync(WallpaperGroup group, IReadOnlyList<string> targets)
    {
        if (targets.Count == 0)
        {
            return;
        }

        var index = PrimaryMonitorIndex();
        if (index >= targets.Count)
        {
            index = 0;
        }

        var path = targets[index];
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".jpg" or ".jpeg" or ".png" or ".bmp"))
        {
            path = await RenderDefaultWallpaperJpegAsync(group, index, path).ConfigureAwait(true);
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
        }

        var (ok, error) = _wallpaper.SetSystemDefaultWallpaper(path);
        if (!ok)
        {
            AppLog.Warn($"更新系统统一壁纸缓存失败：{error}");
        }
    }

    private async Task<string?> RenderDefaultWallpaperJpegAsync(WallpaperGroup group, int index, string fallback)
    {
        try
        {
            var monitor = _monitors[index];
            var source = group.ScreenBlocks.Count > index && group.ScreenBlocks[index].Length > 0
                ? group.ScreenBlocks[index][0]
                : fallback;
            var profiles = ScreenLayoutResolver.Resolve(_monitors, _settings);
            if (index >= profiles.Count)
            {
                return null;
            }

            var profile = profiles[index];
            var layout = BlockLayout.Create(BlockKind.None, 1, monitor.Width, monitor.Height);
            var jpeg = await _composer.RenderAsync(monitor, layout, profile.Scale, new[] { source })
                .ConfigureAwait(true);
            return string.IsNullOrEmpty(jpeg) ? null : jpeg;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"统一壁纸转码失败：{ex.Message}");
            return null;
        }
    }

    /// <summary>主显示器（桌面坐标原点）；找不到时回退到第一台。</summary>
    private int PrimaryMonitorIndex()
    {
        for (var i = 0; i < _monitors.Count; i++)
        {
            if (_monitors[i].Left == 0 && _monitors[i].Top == 0)
            {
                return i;
            }
        }

        return 0;
    }

    private static IReadOnlyList<string> BlockSourcesAt(WallpaperGroup group, int screenIndex)
    {
        if (group.ScreenBlocks.Count == 0)
        {
            return Array.Empty<string>();
        }

        return group.ScreenBlocks[Math.Min(screenIndex, group.ScreenBlocks.Count - 1)];
    }

    private string[] BuildTargetPaths(WallpaperGroup group, int monitorCount)
    {
        var count = Math.Max(1, monitorCount);
        var target = new string[count];
        var same = _settings.MonitorMode == MultiMonitorMode.SameOnAll || group.ScreenBlocks.Count == 1;

        for (var i = 0; i < count; i++)
        {
            var block = group.ScreenBlocks[Math.Min(i, Math.Max(0, group.ScreenBlocks.Count - 1))];
            if (block.Length == 0)
            {
                target[i] = string.Empty;
            }
            else
            {
                target[i] = same ? group.ScreenBlocks[0][0] : block[0];
            }
        }

        return target;
    }

    private void ScheduleNext()
    {
        if (_paused)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        _periodStart = now;
        _nextDue = ComputeNextDue(now);
        _periodLength = _nextDue - now;

        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }

        Tick?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>计算下一次切换的绝对时间：普通模式从当前时间起算，整点基准对齐到整点网格。</summary>
    private DateTimeOffset ComputeNextDue(DateTimeOffset now)
    {
        if (!_settings.AlignToClock)
        {
            return now + Interval;
        }

        var unit = _settings.IntervalUnit
                   ?? ClockAlignedSchedule.InferUnit(_settings.IntervalSeconds);
        return ClockAlignedSchedule.NextDue(now, Interval, unit);
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        Tick?.Invoke(this, EventArgs.Empty);

        if (!_paused && DateTimeOffset.Now >= _nextDue)
        {
            _ = ApplyNextAsync();
        }
    }

    private void PushHistory(WallpaperGroup group)
    {
        _history.Add(group);
        if (_history.Count > MaxHistory)
        {
            _history.RemoveAt(0);
        }
    }

    private bool TryRestoreLastGroup()
    {
        if (_settings.LastGroupBlocks is { Count: > 0 } blocks)
        {
            var screenCount = Math.Max(1, _profiles.Count);
            if (blocks.Count != screenCount)
            {
                return false;
            }

            var restored = new string[screenCount][];
            for (var i = 0; i < screenCount; i++)
            {
                var block = blocks[i];
                if (block.Count == 0)
                {
                    return false;
                }

                foreach (var path in block)
                {
                    if (!File.Exists(path))
                    {
                        return false;
                    }
                }

                // 允许保存时的块数与当前配置不同：应用时按当前配置渲染，
                // 少了就补齐重复、多了只用前几张，这样改过设置后重启也能恢复上次的图。
                restored[i] = block.ToArray();
            }

            _history.Add(new WallpaperGroup(restored, _cursor, _cursor, DateTimeOffset.Now));
            _displayedPaths = BuildTargetPaths(_history[^1], _monitors.Count);
            return true;
        }

        // 旧配置：只有每屏一张的记录，恢复后按当前配置渲染
        var paths = _settings.LastGroupPaths;
        if (paths is not { Count: > 0 })
        {
            return false;
        }

        if (paths.Any(p => !File.Exists(p)))
        {
            return false;
        }

        if (_settings.MonitorMode == MultiMonitorMode.PerMonitor)
        {
            var expected = Math.Max(1, _monitors.Count);
            if (paths.Count != expected)
            {
                return false;
            }
        }

        var single = paths.Select(p => new[] { p }).ToArray();
        var group = new WallpaperGroup(single, _cursor, _cursor, DateTimeOffset.Now);
        _history.Add(group);
        _displayedPaths = BuildTargetPaths(group, _monitors.Count);
        return true;
    }

    private WallpaperGroup? TakeNextGroup()
    {
        if (_nextPreviewValid
            && _nextPreview is not null
            && _nextPreview.AllFilesExist())
        {
            RestoreState(_nextPreviewAfterState);
            var group = _nextPreview;
            InvalidateNextPreview();
            return group;
        }

        InvalidateNextPreview();
        return BuildGroup();
    }

    private void InvalidateNextPreview()
    {
        _nextPreview = null;
        _nextPreviewValid = false;
        _nextPreviewAfterState = default;
    }

    private WallpaperGroup? BuildGroup() => BuildGroupCore(null);

    private WallpaperGroup? RebuildGroup(WallpaperGroup current) => BuildGroupCore(current);

    /// <summary>生成一组壁纸；<paramref name="keepFrom"/> 不为空时尽量保留旧组里仍符合要求的图片。</summary>
    private WallpaperGroup? BuildGroupCore(WallpaperGroup? keepFrom)
    {
        var pool = _library.Files;
        if (pool.Count == 0)
        {
            return null;
        }

        var profiles = _profiles;
        var screenCount = Math.Max(1, profiles.Count);
        var same = _settings.MonitorMode == MultiMonitorMode.SameOnAll;

        var counts = new int[screenCount];
        for (var i = 0; i < screenCount; i++)
        {
            counts[i] = Math.Max(1, ProfileAt(profiles, i)?.BlockCells ?? 1);
        }

        if (same)
        {
            var max = counts.Max();
            for (var i = 0; i < counts.Length; i++)
            {
                counts[i] = max;
            }
        }

        var totalNeeded = counts.Sum();
        var startCursor = _cursor;
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocks = new string[screenCount][];

        if (same)
        {
            var profile = ProfileAt(profiles, 0);
            var keep = keepFrom is null ? null : KeepBlock(OldBlock(keepFrom, 0), profile, counts[0]);
            var shared = PickBlocks(pool, profile, counts[0], totalNeeded, taken, keep);
            for (var i = 0; i < screenCount; i++)
            {
                blocks[i] = shared;
            }
        }
        else
        {
            for (var i = 0; i < screenCount; i++)
            {
                var profile = ProfileAt(profiles, i);
                var keep = keepFrom is null ? null : KeepBlock(OldBlock(keepFrom, i), profile, counts[i]);
                blocks[i] = PickBlocks(pool, profile, counts[i], totalNeeded, taken, keep);
            }
        }

        var anyPicked = blocks.FirstOrDefault(block => block.Length > 0);
        if (anyPicked is null)
        {
            return null;
        }

        var filled = new List<string[]>(screenCount);
        for (var i = 0; i < screenCount; i++)
        {
            filled.Add(blocks[i].Length > 0 ? blocks[i] : anyPicked);
        }

        return new WallpaperGroup(filled, startCursor, _cursor, DateTimeOffset.Now);
    }

    private static IReadOnlyList<string> OldBlock(WallpaperGroup group, int index)
        => index < group.ScreenBlocks.Count ? group.ScreenBlocks[index] : Array.Empty<string>();

    /// <summary>从旧的一组里挑出仍然可用的图片：文件存在、方向符合（若开启比例匹配）。</summary>
    private IReadOnlyList<string> KeepBlock(
        IReadOnlyList<string> oldBlock,
        EffectiveScreenProfile? profile,
        int count)
    {
        if (oldBlock.Count == 0)
        {
            return Array.Empty<string>();
        }

        BlockOrientation? want = null;
        if (profile is { AspectMatch: true } && _aspects.IsReady)
        {
            want = profile.Layout.CellOrientation;
        }

        var keep = new List<string>(Math.Min(count, oldBlock.Count));
        foreach (var path in oldBlock)
        {
            if (keep.Count >= count)
            {
                break;
            }

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                continue;
            }

            if (want is { } orientation && !_aspects.Matches(path, orientation))
            {
                continue;
            }

            if (keep.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            keep.Add(path);
        }

        return keep;
    }

    private static EffectiveScreenProfile? ProfileAt(IReadOnlyList<EffectiveScreenProfile> profiles, int index)
    {
        if (profiles.Count == 0)
        {
            return null;
        }

        return profiles[Math.Min(index, profiles.Count - 1)];
    }

    /// <summary>为一块屏幕取 count 张图（尽量不与已选的重复，并按比例匹配过滤）。</summary>
    private string[] PickBlocks(
        IReadOnlyList<string> pool,
        EffectiveScreenProfile? profile,
        int count,
        int totalNeeded,
        HashSet<string> taken,
        IReadOnlyList<string>? keep = null)
    {
        count = Math.Max(1, count);

        BlockOrientation? want = null;
        if (profile is { AspectMatch: true })
        {
            want = profile.Layout.CellOrientation;
        }

        if (want is not null && !_aspects.IsReady)
        {
            // 方向索引还没建好：先不筛选，等索引就绪后下一组生效
            want = null;
        }

        var picked = new List<string>(count);

        // 先放进旧组里仍然合格的那几张（保持原来的顺序与位置）
        if (keep is { Count: > 0 })
        {
            foreach (var path in keep)
            {
                if (picked.Count >= count)
                {
                    break;
                }

                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    continue;
                }

                if (want is { } keepOrientation && !_aspects.Matches(path, keepOrientation))
                {
                    continue;
                }

                if (picked.Contains(path, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                picked.Add(path);
                taken.Add(path);
            }
        }

        var availableRaw = want is { } orientation
            ? _aspects.CountMatching(pool, orientation)
            : pool.Count;

        if (want is not null && availableRaw == 0)
        {
            // 池里没有该方向的图片：真正回退为不筛选
            _aspectHint = "池中没有符合比例匹配的图片，已回退为不筛选";
            want = null;
            availableRaw = pool.Count;
        }
        else if (want is not null && availableRaw < count)
        {
            _aspectHint = "符合比例匹配的图片不足，同屏可能出现重复图片";
        }

        var available = Math.Max(1, availableRaw);
        var strict = available >= totalNeeded && available >= count;
        var attempts = 0;
        var maxAttempts = Math.Min(pool.Count * 4 + 40, count * 30 + 120);

        while (picked.Count < count && attempts < maxAttempts)
        {
            attempts++;
            var candidate = TakeOne(pool, want);
            if (candidate is null)
            {
                break;
            }

            if (!File.Exists(candidate))
            {
                continue;
            }

            if (strict)
            {
                if (picked.Contains(candidate, StringComparer.OrdinalIgnoreCase)
                    || taken.Contains(candidate))
                {
                    continue;
                }

                if (picked.Count > 0
                    && string.Equals(picked[^1], candidate, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (picked.Count > 0
                     && pool.Count > 1
                     && string.Equals(picked[^1], candidate, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            picked.Add(candidate);
        }

        if (picked.Count == 0)
        {
            // 极端情况（图片都被过滤掉了）：退回不限方向再取一次
            if (want is not null)
            {
                var fallback = TakeOne(pool, null);
                if (!string.IsNullOrEmpty(fallback))
                {
                    picked.Add(fallback);
                }
            }

            if (picked.Count == 0)
            {
                return Array.Empty<string>();
            }
        }

        var initial = picked.ToArray();
        for (var i = 0; picked.Count < count; i++)
        {
            picked.Add(initial[i % initial.Length]);
        }

        foreach (var path in picked)
        {
            taken.Add(path);
        }

        return picked.ToArray();
    }

    /// <summary>按播放模式取下一张图；带方向过滤，过滤不到时回退为不筛选。</summary>
    private string? TakeOne(IReadOnlyList<string> pool, BlockOrientation? want)
    {
        if (pool.Count == 0)
        {
            return null;
        }

        if (_settings.Mode == PlaybackMode.Sequential)
        {
            var tries = 0;
            while (tries < pool.Count)
            {
                var path = pool[_cursor % pool.Count];
                _cursor = (_cursor + 1) % pool.Count;
                tries++;
                if (want is null || _aspects.Matches(path, want.Value))
                {
                    return path;
                }
            }

            var fallback = pool[_cursor % pool.Count];
            _cursor = (_cursor + 1) % pool.Count;
            return fallback;
        }

        if (_bag.Count == 0 || _bagPos >= _bag.Count)
        {
            RefillBag(pool);
        }

        if (_bag.Count == 0)
        {
            return null;
        }

        var scanned = 0;
        while (scanned < _bag.Count)
        {
            var value = _bag[_bagPos % _bag.Count];
            _bagPos++;
            scanned++;
            if (want is null || _aspects.Matches(value, want.Value))
            {
                return value;
            }
        }

        var tail = _bag[_bagPos % _bag.Count];
        _bagPos++;
        return tail;
    }

    private void RefillBag(IReadOnlyList<string> pool)
    {
        _bag.Clear();
        _bag.AddRange(pool);

        for (var i = _bag.Count - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (_bag[i], _bag[j]) = (_bag[j], _bag[i]);
        }

        if (_bag.Count > 1
            && _lastPickedPath is not null
            && string.Equals(_bag[0], _lastPickedPath, StringComparison.OrdinalIgnoreCase))
        {
            (_bag[0], _bag[1]) = (_bag[1], _bag[0]);
        }

        _bagPos = 0;
    }

    private (int Cursor, int BagPos, string[] Bag) SnapshotState()
        => (_cursor, _bagPos, _bag.ToArray());

    private void RestoreState((int Cursor, int BagPos, string[] Bag) state)
    {
        _cursor = state.Cursor;
        _bagPos = state.BagPos;
        _bag.Clear();
        _bag.AddRange(state.Bag);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _switchGate.Dispose();
    }
}
