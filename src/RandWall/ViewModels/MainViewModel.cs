using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using RandWall.Helpers;
using RandWall.Models;
using RandWall.Services;
using RandWall.Views;

namespace RandWall.ViewModels;

/// <summary>主窗口 ViewModel：串起设置、壁纸池、轮换引擎与界面状态。</summary>
public sealed class MainViewModel : ObservableObject
{
    private const int ThumbnailSampleCount = 24;

    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly PlaybackEngine _engine;
    private readonly ThumbnailService _thumbnails;
    private readonly AutoStartService _autoStart;
    private readonly UpdateService _updates;
    private readonly CompositeWallpaperService _composer;
    private readonly ImageAspectService _aspects;
    private readonly DispatcherTimer _saveTimer;

    private int _selectedSection;
    private bool _isBusy;
    private string _busyText = string.Empty;
    private bool _isLoadingThumbnails;
    private bool _autoStartEnabled;
    private bool _suppressSettingsSync;
    private bool _suppressScreenApply;
    private string _statusMessage = string.Empty;
    private CancellationTokenSource? _thumbnailCts;
    private string _screenPreviewKey = string.Empty;
    private bool _screenSettingsDirty;
    private int _screenSettingsTab;

    private Version? _latestVersion;
    private string _latestReleaseUrl = UpdateService.ReleasesUrl;
    private bool _updateChecking;
    private string _updateStatusText = string.Empty;

    private static readonly IntervalUnitOption UnitMinutes = new(60, "分钟", IntervalUnit.Minutes);
    private static readonly IntervalUnitOption UnitHours = new(3600, "小时", IntervalUnit.Hours);
    private static readonly IntervalUnitOption UnitDays = new(86400, "天", IntervalUnit.Days);

    private IntervalUnitOption _intervalUnit;
    private decimal? _intervalValue;
    private bool _syncingInterval;
    private int _selectedPreviewTab;

    public MainViewModel(
        SettingsService settingsService,
        AppSettings settings,
        PlaybackEngine engine,
        ThumbnailService thumbnails,
        AutoStartService autoStart,
        UpdateService updates,
        CompositeWallpaperService composer,
        ImageAspectService aspects)
    {
        _settings = settings;
        _settingsService = settingsService;
        _engine = engine;
        _thumbnails = thumbnails;
        _autoStart = autoStart;
        _updates = updates;
        _composer = composer;
        _aspects = aspects;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            SaveSettingsNow();
        };

        ScaleOptions = new List<ScaleOption>
        {
            new(WallpaperScale.Fill, "填充", "铺满屏幕，多余部分裁掉"),
            new(WallpaperScale.Fit, "适应", "完整显示，可能留黑边"),
            new(WallpaperScale.Stretch, "拉伸", "拉伸铺满，可能变形"),
            new(WallpaperScale.Center, "居中", "原始大小居中"),
            new(WallpaperScale.Tile, "平铺", "按原始大小重复排列"),
            new(WallpaperScale.Span, "跨屏", "一张图横跨所有屏幕"),
        };

        _selectedScale = ScaleOptions.First(o => o.Value == _settings.Scale);
        ScreenScaleOptions = ScaleOptions.Where(o => o.Value != WallpaperScale.Span).ToList();

        IntervalUnits = new[] { UnitMinutes, UnitHours, UnitDays };
        _intervalUnit = _settings.IntervalUnit is { } savedUnit
            ? OptionFor(savedUnit)
            : PickBestUnit(_settings.IntervalSeconds);
        _intervalValue = ToDisplay(_settings.IntervalSeconds, _intervalUnit);
        _settings.IntervalUnit ??= _intervalUnit.Unit;

        // 配置里可能存有与「整点基准」不兼容的分钟值，启动时先校正
        EnsureAlignedMinutes();

        NextCommand = new RelayCommand(() => _ = _engine.ApplyNextAsync(), () => HasWallpapers && !IsBusy);
        PreviousCommand = new RelayCommand(() => _ = _engine.ApplyPreviousAsync(), () => _engine.History.Count > 1);
        RerollNextCommand = new RelayCommand(RerollNextPreview, () => HasWallpapers && IsRandom);
        TogglePauseCommand = new RelayCommand(() => _engine.TogglePause(), () => HasWallpapers);
        RefreshCommand = new RelayCommand(() => _ = RescanAsync());
        RemoveFolderCommand = new RelayCommand<FolderItemViewModel>(item => _ = RemoveFolderAsync(item));
        SelectSectionCommand = new RelayCommand<string>(SelectSection);
        SetModeCommand = new RelayCommand<string>(SetMode);
        SetLayoutCommand = new RelayCommand<string>(SetLayout);
        SetBlockKindCommand = new RelayCommand<string>(SetBlockKind);
        RefreshMonitorsCommand = new RelayCommand(() => _ = RefreshScreensAsync());
        RefreshScreenWallpaperCommand = new RelayCommand(
            () => _ = RefreshScreenWallpaperAsync(),
            () => HasWallpapers && !IsBusy);
        SetIntervalCommand = new RelayCommand<string>(SetInterval);
        SelectPreviewTabCommand = new RelayCommand<string>(SelectPreviewTab);
        OpenDataFolderCommand = new RelayCommand(OpenDataFolder);
        CheckUpdateCommand = new RelayCommand(() => _ = CheckForUpdatesAsync(manual: true), () => !_updateChecking);
        OpenGitHubCommand = new RelayCommand(() => OpenUrl(UpdateService.RepositoryUrl));
        OpenReleasesCommand = new RelayCommand(() => OpenUrl(_latestReleaseUrl));
        IgnoreUpdateCommand = new RelayCommand(IgnoreUpdate, () => ShowUpdateBadge);

        _engine.Changed += OnEngineChanged;
        _engine.Tick += OnEngineTick;
        _engine.GroupApplied += OnGroupApplied;
    }

    // ---------------- 导航 ----------------

    public int SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (!SetProperty(ref _selectedSection, value))
            {
                return;
            }

            OnPropertyChanged(nameof(IsPlaybackPage));
            OnPropertyChanged(nameof(IsScreenPage));
            OnPropertyChanged(nameof(IsLibraryPage));
            OnPropertyChanged(nameof(IsSettingsPage));
            _settings.SelectedSection = value;
            ScheduleSave();
        }
    }

    /// <summary>页面顺序：0 播放、1 屏幕、2 壁纸库、3 设置。</summary>
    public bool IsPlaybackPage => _selectedSection == 0;

    public bool IsScreenPage => _selectedSection == 1;

    public bool IsLibraryPage => _selectedSection == 2;

    public bool IsSettingsPage => _selectedSection == 3;

    public RelayCommand<string> SelectSectionCommand { get; }

    // ---------------- 屏幕页 ----------------

    /// <summary>屏幕列表或显示器布局变化（屏幕页据此重绘布局概览）。</summary>
    public event EventHandler? ScreenLayoutChanged;

    public IReadOnlyList<MonitorInfo> Monitors => _engine.Monitors;

    /// <summary>每块显示器的单屏设置条目。</summary>
    public ObservableCollection<ScreenSettingItemViewModel> ScreenItems { get; } = new();

    public bool HasScreenItems => ScreenItems.Count > 0;

    /// <summary>单屏可选缩放方式（不含「跨屏」，跨屏是全局排列语义）。</summary>
    public IReadOnlyList<ScaleOption> ScreenScaleOptions { get; }

    public string ScreenPageSummary
    {
        get
        {
            var count = _engine.Monitors.Count;
            if (count == 0)
            {
                return "未检测到显示器";
            }

            var mode = _settings.MonitorMode == MultiMonitorMode.PerMonitor ? "每屏不同" : "全部相同";
            var composite = _engine.UsesComposite ? " · 逐屏合成" : string.Empty;
            return $"{count} 块屏幕 · {mode}{composite}";
        }
    }

    /// <summary>「全部相同」时单屏设置不生效。</summary>
    public bool CanEditScreenOverrides => IsPerMonitor;

    public string ScreenOverrideNote => IsPerMonitor
        ? "单块屏幕可以覆盖全局的缩放方式、比例匹配与分块"
        : "「全部相同」时所有屏幕共用同一组图片，单屏设置暂不生效";

    /// <summary>比例匹配：横屏只用横图、竖屏只用竖图。</summary>
    public bool AspectMatch
    {
        get => _settings.AspectMatch;
        set
        {
            if (value == _settings.AspectMatch)
            {
                return;
            }

            _settings.AspectMatch = value;
            OnPropertyChanged();
            NotifyAspectHint();
            ApplyScreenSettings();
        }
    }

    public bool IsBlockNone => _settings.BlockMode == BlockKind.None;

    public bool IsBlockSplit => _settings.BlockMode == BlockKind.Split;

    public bool IsBlockGrid => _settings.BlockMode == BlockKind.Grid;

    public bool ShowBlockCount => _settings.BlockMode != BlockKind.None;

    public IReadOnlyList<int> BlockCountChoices => BlockLayout.CountChoices(_settings.BlockMode);

    public int SelectedBlockCount
    {
        get => _settings.BlockCount;
        set
        {
            // ComboBox 在 ItemsSource 重建时会先写入 0，这里忽略这类占位值
            if (value <= 0)
            {
                return;
            }

            var clamped = BlockLayout.ClampCount(_settings.BlockMode, value);
            if (clamped == _settings.BlockCount)
            {
                return;
            }

            _settings.BlockCount = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BlockSummary));
            ApplyScreenSettings();
        }
    }

    public string BlockSummary
    {
        get
        {
            if (_settings.BlockMode == BlockKind.None)
            {
                return "整块屏幕显示一张壁纸";
            }

            var screens = _engine.Monitors;
            return screens.Count == 0
                ? BlockLayout.Describe(_settings.BlockMode, _settings.BlockCount)
                : $"每屏 {BlockLayout.Describe(_settings.BlockMode, _settings.BlockCount)}";
        }
    }

    public string BlockHint
    {
        get
        {
            switch (_settings.BlockMode)
            {
                case BlockKind.Split:
                    return "竖屏切成若干横向条带，横屏切成若干纵向条带；缩放方式对每个块生效";
                case BlockKind.Grid:
                    return "保持屏幕方向按网格均分（2×2 / 3×3 / 4×4）；缩放方式对每个块生效";
                default:
                    return "开启后一块屏幕可以同时显示多张壁纸，按块数均分并逐块应用缩放方式";
            }
        }
    }

    public RelayCommand<string> SetBlockKindCommand { get; }

    public RelayCommand RefreshMonitorsCommand { get; }

    /// <summary>按当前屏幕设置重新取一组图并应用到桌面。</summary>
    public RelayCommand RefreshScreenWallpaperCommand { get; }

    /// <summary>设置区页签：全局 + 每块显示器各一个。</summary>
    public ObservableCollection<ScreenTabViewModel> ScreenTabs { get; } = new();

    /// <summary>当前页签：0 = 全局，1..N = 第 N 块显示器。</summary>
    public int ScreenSettingsTab
    {
        get => _screenSettingsTab;
        set
        {
            var clamped = Math.Clamp(value, 0, Math.Max(0, ScreenTabs.Count - 1));
            if (SetProperty(ref _screenSettingsTab, clamped))
            {
                OnPropertyChanged(nameof(IsGlobalSettingsTab));
                OnPropertyChanged(nameof(IsPerScreenSettingsTab));
            }

            SyncTabSelection();
        }
    }

    public bool IsGlobalSettingsTab => _screenSettingsTab == 0;

    public bool IsPerScreenSettingsTab => _screenSettingsTab > 0;

    /// <summary>设置已改动但还没有重新取图应用到桌面。</summary>
    public bool HasPendingScreenChanges => _screenSettingsDirty && HasWallpapers;

    public string PendingScreenNote => HasPendingScreenChanges
        ? "设置已保存。点「刷新壁纸」按新设置重新取图；下一次自动切换也会生效。"
        : string.Empty;

    // ---------------- 播放状态 ----------------

    public bool HasWallpapers => _engine.HasContent;

    public bool IsPaused => _engine.IsPaused;

    public string PlayStateText => _engine.IsPaused
        ? "已暂停"
        : HasWallpapers ? "自动轮换中" : "等待添加壁纸";

    public string PauseButtonText => _engine.IsPaused ? "继续" : "暂停";

    public string PoolSummary => _engine.PoolCount == 0
        ? "壁纸池为空"
        : $"共 {_engine.PoolCount} 张图片";

    public string MonitorSummary => ScreenPageSummary;

    public string NextSwitchText
    {
        get
        {
            if (!HasWallpapers)
            {
                return "添加壁纸文件夹后开始";
            }

            if (_engine.IsPaused)
            {
                return "已暂停 · 不会自动切换";
            }

            return $"下次切换 · {FormatSpan(_engine.Remaining)}";
        }
    }

    public string NextSwitchCaption
    {
        get
        {
            if (!HasWallpapers)
            {
                return "添加壁纸文件夹后开始";
            }

            return _engine.IsPaused ? "已暂停 · 不会自动切换" : "距离下一次自动切换";
        }
    }

    public double CountdownProgress => HasWallpapers ? _engine.Progress : 0;

    public string CountdownText => !HasWallpapers
        ? "--:--"
        : _engine.IsPaused ? "暂停" : FormatSpan(_engine.Remaining);

    public string ErrorMessage => _engine.LastError ?? string.Empty;

    public bool HasError => !string.IsNullOrEmpty(_engine.LastError);

    public string Hint => _engine.Hint ?? string.Empty;

    public bool HasHint => !string.IsNullOrEmpty(_engine.Hint);

    /// <summary>比例匹配的提示（例如池中没有对应方向的图片）。</summary>
    public string AspectHint => _engine.AspectHint ?? string.Empty;

    public bool HasAspectHint => !string.IsNullOrEmpty(_engine.AspectHint);

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RaiseCommandStates();
            }
        }
    }

    public string BusyText
    {
        get => _busyText;
        private set => SetProperty(ref _busyText, value);
    }

    public RelayCommand NextCommand { get; }

    public RelayCommand PreviousCommand { get; }

    public RelayCommand RerollNextCommand { get; }

    public RelayCommand TogglePauseCommand { get; }

    public RelayCommand RefreshCommand { get; }

    // ---------------- 播放设置 ----------------

    public bool IsSequential => _settings.Mode == PlaybackMode.Sequential;

    public bool IsRandom => _settings.Mode == PlaybackMode.Random;

    public bool IsPerMonitor => _settings.MonitorMode == MultiMonitorMode.PerMonitor;

    public bool IsSameOnAll => _settings.MonitorMode == MultiMonitorMode.SameOnAll;

    public IReadOnlyList<IntervalUnitOption> IntervalUnits { get; }

    /// <summary>间隔数值（配合 <see cref="SelectedIntervalUnit"/> 使用）。</summary>
    public decimal? IntervalValue
    {
        get => _intervalValue;
        set
        {
            if (_intervalValue == value)
            {
                return;
            }

            _intervalValue = value;
            OnPropertyChanged();
            ApplyIntervalFromUi();
        }
    }

    public IntervalUnitOption SelectedIntervalUnit
    {
        get => _intervalUnit;
        set
        {
            if (value is null || ReferenceEquals(value, _intervalUnit))
            {
                return;
            }

            _intervalUnit = value;
            OnPropertyChanged();
            _settings.IntervalUnit = value.Unit;

            // 切换单位时保持总时长不变，只换算显示值
            _syncingInterval = true;
            _intervalValue = ToDisplay(_settings.IntervalSeconds, value);
            OnPropertyChanged(nameof(IntervalValue));
            _syncingInterval = false;
            OnPropertyChanged(nameof(IntervalText));

            // 整点基准下分钟只能取 60 的约数，切到分钟时把旧值吸附过去
            if (_settings.AlignToClock && value == UnitMinutes)
            {
                EnsureAlignedMinutes();
            }

            OnPropertyChanged(nameof(UseAlignedMinutePicker));
            OnPropertyChanged(nameof(SelectedAlignedMinute));
            OnPropertyChanged(nameof(AlignToClockHint));

            ScheduleSave();
            _engine.OnSettingsChanged();
        }
    }

    public string IntervalText => FormatInterval(_settings.IntervalSeconds);

    private void ApplyIntervalFromUi()
    {
        if (_syncingInterval)
        {
            return;
        }

        var value = (double)(_intervalValue ?? 0);
        if (value <= 0)
        {
            _syncingInterval = true;
            _intervalValue = ToDisplay(_settings.IntervalSeconds, _intervalUnit);
            OnPropertyChanged(nameof(IntervalValue));
            _syncingInterval = false;
            return;
        }

        var seconds = (long)Math.Round(value * _intervalUnit.Seconds);
        seconds = Math.Clamp(seconds, SettingsService.MinIntervalSeconds, SettingsService.MaxIntervalSeconds);
        if (seconds == _settings.IntervalSeconds)
        {
            return;
        }

        _settings.IntervalSeconds = seconds;
        OnPropertyChanged(nameof(IntervalText));
        _engine.OnSettingsChanged();
        ScheduleSave();
    }

    /// <summary>整点基准：开启后切换时间对齐到整点，而不是从当前时刻起算。</summary>
    public bool AlignToClock
    {
        get => _settings.AlignToClock;
        set
        {
            if (value == _settings.AlignToClock)
            {
                return;
            }

            _settings.AlignToClock = value;

            if (value && _intervalUnit == UnitMinutes)
            {
                EnsureAlignedMinutes();
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(UseAlignedMinutePicker));
            OnPropertyChanged(nameof(SelectedAlignedMinute));
            OnPropertyChanged(nameof(AlignToClockHint));
            ScheduleSave();
            _engine.OnSettingsChanged();
        }
    }

    public string AlignToClockHint
    {
        get
        {
            if (!_settings.AlignToClock)
            {
                return "关闭时从当前时刻开始计时";
            }

            if (_intervalUnit == UnitHours)
            {
                return "以整点起算：例如间隔 2 小时，会在 14:00、16:00 切换";
            }

            if (_intervalUnit == UnitDays)
            {
                return "以 0 点起算：例如间隔 1 天，会在每天 00:00 切换";
            }

            return "以整点起算：例如 24 分、间隔 10 分钟，下次在 30 分";
        }
    }

    /// <summary>整点基准 + 分钟单位时，输入框换成「能整除 60」的下拉。</summary>
    public bool UseAlignedMinutePicker => _settings.AlignToClock && _intervalUnit == UnitMinutes;

    public IReadOnlyList<AlignedMinuteOption> AlignedMinuteOptions { get; } = AlignedMinuteOption.CreateAll();

    public AlignedMinuteOption? SelectedAlignedMinute
    {
        get
        {
            var minutes = Math.Max(1, _settings.IntervalSeconds / 60);
            foreach (var option in AlignedMinuteOptions)
            {
                if (option.Minutes == minutes)
                {
                    return option;
                }
            }

            return null;
        }
        set
        {
            if (value is null || value.Minutes <= 0)
            {
                return;
            }

            var seconds = value.Minutes * 60;
            if (seconds == _settings.IntervalSeconds)
            {
                return;
            }

            ApplyIntervalSeconds(seconds, keepUnit: true);
        }
    }

    /// <summary>把当前分钟间隔吸附到最近的「60 的约数」。</summary>
    private void EnsureAlignedMinutes()
    {
        if (!_settings.AlignToClock || _intervalUnit != UnitMinutes)
        {
            return;
        }

        var seconds = _settings.IntervalSeconds;
        var minutes = (long)Math.Round(seconds / 60.0);
        var target = AlignedMinuteOptions[0];

        foreach (var option in AlignedMinuteOptions)
        {
            var distance = Math.Abs(option.Minutes - minutes);
            var bestDistance = Math.Abs(target.Minutes - minutes);
            if (distance < bestDistance
                || (distance == bestDistance && option.Minutes < target.Minutes))
            {
                target = option;
            }
        }

        if (target.Minutes * 60 == seconds)
        {
            return;
        }

        _settings.IntervalSeconds = target.Minutes * 60;

        _syncingInterval = true;
        _intervalValue = ToDisplay(_settings.IntervalSeconds, _intervalUnit);
        OnPropertyChanged(nameof(IntervalValue));
        _syncingInterval = false;

        OnPropertyChanged(nameof(IntervalText));
        OnPropertyChanged(nameof(SelectedAlignedMinute));
        StatusMessage = $"整点基准下分钟间隔需能整除 60，已从 {minutes} 分钟调整为 {target.Minutes} 分钟";
        ScheduleSave();
        _engine.OnSettingsChanged();
    }

    private void SetInterval(string? value)
    {
        if (!long.TryParse(value, out var seconds))
        {
            return;
        }

        ApplyIntervalSeconds(seconds);
    }

    private void ApplyIntervalSeconds(long seconds, bool keepUnit = false)
    {
        seconds = Math.Clamp(seconds, SettingsService.MinIntervalSeconds, SettingsService.MaxIntervalSeconds);
        _settings.IntervalSeconds = seconds;

        var unit = keepUnit ? _intervalUnit : PickBestUnit(seconds);
        _syncingInterval = true;
        _intervalUnit = unit;
        _intervalValue = ToDisplay(seconds, unit);
        OnPropertyChanged(nameof(IntervalValue));
        OnPropertyChanged(nameof(SelectedIntervalUnit));
        _syncingInterval = false;
        _settings.IntervalUnit = unit.Unit;

        OnPropertyChanged(nameof(IntervalText));
        OnPropertyChanged(nameof(UseAlignedMinutePicker));
        OnPropertyChanged(nameof(SelectedAlignedMinute));
        OnPropertyChanged(nameof(AlignToClockHint));
        ScheduleSave();
        _engine.OnSettingsChanged();
    }

    private static IntervalUnitOption PickBestUnit(long seconds)
    {
        return ClockAlignedSchedule.InferUnit(seconds) switch
        {
            IntervalUnit.Days => UnitDays,
            IntervalUnit.Hours => UnitHours,
            _ => UnitMinutes,
        };
    }

    private static IntervalUnitOption OptionFor(IntervalUnit unit)
    {
        return unit switch
        {
            IntervalUnit.Days => UnitDays,
            IntervalUnit.Hours => UnitHours,
            _ => UnitMinutes,
        };
    }

    private static decimal? ToDisplay(long seconds, IntervalUnitOption unit)
        => Math.Round((decimal)seconds / unit.Seconds, 2);

    private static string FormatInterval(long seconds)
    {
        if (seconds < 3600)
        {
            return $"{seconds / 60} 分钟";
        }

        if (seconds < 86400)
        {
            var hours = seconds / 3600;
            var minutes = (seconds % 3600) / 60;
            return minutes == 0 ? $"{hours} 小时" : $"{hours} 小时 {minutes} 分";
        }

        var days = seconds / 86400;
        var rest = (seconds % 86400) / 3600;
        return rest == 0 ? $"{days} 天" : $"{days} 天 {rest} 小时";
    }

    public IReadOnlyList<ScaleOption> ScaleOptions { get; }

    private ScaleOption _selectedScale;

    public ScaleOption SelectedScale
    {
        get => _selectedScale;
        set
        {
            if (value is null || ReferenceEquals(_selectedScale, value))
            {
                return;
            }

            _selectedScale = value;
            _settings.Scale = value.Value;
            OnPropertyChanged();

            if (value.Value == WallpaperScale.Span)
            {
                // 跨屏是把所有屏幕当成一张大画布，与分块互斥
                var hadBlock = _settings.BlockMode != BlockKind.None;
                if (hadBlock)
                {
                    _settings.BlockMode = BlockKind.None;
                    _settings.BlockCount = 1;
                    NotifyBlockState();
                    StatusMessage = "「跨屏」与分块互斥，已关闭分块";
                }

                if (_settings.MonitorMode != MultiMonitorMode.SameOnAll)
                {
                    _settings.MonitorMode = MultiMonitorMode.SameOnAll;
                    OnPropertyChanged(nameof(IsPerMonitor));
                    OnPropertyChanged(nameof(IsSameOnAll));
                    NotifyScreenOverrideState();
                }
            }

            ApplyScreenSettings();
        }
    }

    public RelayCommand<string> SetModeCommand { get; }

    public RelayCommand<string> SetLayoutCommand { get; }

    public RelayCommand<string> SetIntervalCommand { get; }

    // ---------------- 壁纸库 ----------------

    public ObservableCollection<FolderItemViewModel> Folders { get; } = new();

    public ObservableCollection<ThumbnailItemViewModel> Thumbnails { get; } = new();

    public ObservableCollection<MonitorCardViewModel> MonitorCards { get; } = new();

    /// <summary>预览页签：0 = 当前，1 = 上一组，2 = 下一组。</summary>
    public int SelectedPreviewTab
    {
        get => _selectedPreviewTab;
        set
        {
            var clamped = Math.Clamp(value, 0, 2);
            if (_selectedPreviewTab == clamped)
            {
                return;
            }

            _selectedPreviewTab = clamped;
            _screenPreviewKey = string.Empty;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCurrentTab));
            OnPropertyChanged(nameof(IsPreviousTab));
            OnPropertyChanged(nameof(IsNextTab));
            OnPropertyChanged(nameof(ShowRerollButton));
            OnPropertyChanged(nameof(PreviewCaption));
            UpdateMonitorCards();
        }
    }

    public bool IsCurrentTab => _selectedPreviewTab == 0;

    public bool IsPreviousTab => _selectedPreviewTab == 1;

    public bool IsNextTab => _selectedPreviewTab == 2;

    /// <summary>「重 roll」只在随机模式的「下一组」页签上出现。</summary>
    public bool ShowRerollButton => _selectedPreviewTab == 2 && IsRandom && HasWallpapers;

    public string PreviewCaption => _selectedPreviewTab switch
    {
        1 => "上一组",
        2 => "下一组",
        _ => "当前壁纸",
    };

    public bool HasPreviewEmpty => MonitorCards.Count == 0 || MonitorCards.All(c => !c.HasPath);

    public string PreviewEmptyText => _selectedPreviewTab switch
    {
        1 => "还没有上一组，切换过一次后可以在这里回看",
        2 => "还没有可预览的下一组",
        _ => "等待壁纸",
    };

    public RelayCommand<string> SelectPreviewTabCommand { get; }

    public RelayCommand<FolderItemViewModel> RemoveFolderCommand { get; }

    public string FolderSummary => Folders.Count == 0
        ? "还没有添加文件夹"
        : $"{Folders.Count} 个文件夹 · {_engine.PoolCount} 张图片";

    public bool HasFolders => Folders.Count > 0;

    public bool IncludeSubfolders
    {
        get => _settings.IncludeSubfolders;
        set
        {
            if (value == _settings.IncludeSubfolders)
            {
                return;
            }

            _settings.IncludeSubfolders = value;
            OnPropertyChanged();
            ScheduleSave();
            _ = RescanAsync();
        }
    }

    public bool IsLoadingThumbnails
    {
        get => _isLoadingThumbnails;
        private set => SetProperty(ref _isLoadingThumbnails, value);
    }

    public bool HasThumbnails => Thumbnails.Count > 0;

    /// <summary>缩略图墙的说明：从壁纸池里均匀抽取了多少张。</summary>
    public string ThumbnailSummary => Thumbnails.Count == 0
        ? "暂无图片"
        : $"均匀抽取 {Thumbnails.Count} / {_engine.PoolCount} 张";

    // ---------------- 应用设置 ----------------

    public bool AutoStart
    {
        get => _autoStartEnabled;
        set
        {
            if (value == _autoStartEnabled)
            {
                return;
            }

            if (!_autoStart.SetEnabled(value))
            {
                StatusMessage = "无法修改开机自启：注册表写入失败";
                OnPropertyChanged();
                return;
            }

            _autoStartEnabled = value;
            _settings.AutoStart = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public bool MinimizeToTray
    {
        get => _settings.MinimizeToTray;
        set
        {
            if (value == _settings.MinimizeToTray)
            {
                return;
            }

            _settings.MinimizeToTray = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public bool StartMinimized
    {
        get => _settings.StartMinimized;
        set
        {
            if (value == _settings.StartMinimized)
            {
                return;
            }

            _settings.StartMinimized = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public bool StartPaused
    {
        get => _settings.StartPaused;
        set
        {
            if (value == _settings.StartPaused)
            {
                return;
            }

            _settings.StartPaused = value;
            OnPropertyChanged();
            ScheduleSave();
        }
    }

    public string DataFolderPath => _settingsService.DataDirectory;

    public string VersionText
    {
        get
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version;
            return version is null ? "v1.0.0" : $"v{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    /// <summary>GitHub 仓库地址。</summary>
    public string GitHubUrl => UpdateService.RepositoryUrl;

    /// <summary>发现比当前更新的正式版本（无论是否忽略）。</summary>
    public bool HasUpdate => _latestVersion is not null && _latestVersion > _updates.CurrentVersion;

    /// <summary>该新版本已被用户忽略。</summary>
    public bool IsUpdateIgnored => HasUpdate && IsVersionIgnored(_latestVersion!);

    /// <summary>红点：有新版本且未被忽略。</summary>
    public bool ShowUpdateBadge => HasUpdate && !IsUpdateIgnored;

    public bool IsUpdateChecking => _updateChecking;

    public string UpdateStatusText
    {
        get => _updateStatusText;
        private set => SetProperty(ref _updateStatusText, value);
    }

    public RelayCommand OpenDataFolderCommand { get; }

    public RelayCommand CheckUpdateCommand { get; }

    public RelayCommand OpenGitHubCommand { get; }

    public RelayCommand OpenReleasesCommand { get; }

    public RelayCommand IgnoreUpdateCommand { get; }

    // ---------------- 生命周期 ----------------

    public async Task InitializeAsync()
    {
        _suppressSettingsSync = true;
        _autoStartEnabled = _autoStart.IsEnabled;
        if (_autoStartEnabled != _settings.AutoStart)
        {
            _settings.AutoStart = _autoStartEnabled;
        }

        _suppressSettingsSync = false;
        OnPropertyChanged(nameof(AutoStart));

        SelectedSection = Math.Clamp(_settings.SelectedSection, 0, 3);

        IsBusy = true;
        BusyText = "正在扫描壁纸…";
        try
        {
            // 先扫描一次；开启比例匹配时等方向索引建好再取图，避免第一组不匹配
            await _engine.RefreshLibraryAsync(force: true).ConfigureAwait(true);
            if (NeedsAspectIndex() && _engine.Library.Files.Count > 0)
            {
                BusyText = "正在识别图片方向…";
                await EnsureAspectIndexAsync().ConfigureAwait(true);
            }

            await _engine.StartAsync(restoreLastGroup: true).ConfigureAwait(true);
            RefreshAll(syncFolders: true);
            SyncScreenItems();
            NotifyScreenSummary();
            NotifyScreenOverrideState();
            NotifyBlockState();
            ScreenLayoutChanged?.Invoke(this, EventArgs.Empty);
            await LoadThumbnailsAsync().ConfigureAwait(true);
            UpdateMonitorCards();
            await UpdateMonitorPreviewsAsync().ConfigureAwait(true);

            if (!_aspects.IsReady)
            {
                _ = RefreshAspectIndexAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("初始化失败", ex);
            StatusMessage = $"初始化失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }

        // 启动后静默检查一次更新；失败不打扰用户
        _ = CheckForUpdatesAsync(manual: false);
    }

    public void SaveSettingsNow()
    {
        var group = _engine.CurrentGroup;
        if (group is not null)
        {
            _settings.LastGroupBlocks = group.ScreenBlocks
                .Select(block => block.ToList())
                .ToList();
            _settings.LastGroupPaths = group.FirstPaths.ToList();
        }

        _settings.Cursor = _engine.Cursor;
        _settingsService.Save(_settings);
    }

    public void Shutdown()
    {
        _saveTimer.Stop();
        SaveSettingsNow();
        _thumbnailCts?.Cancel();
        _engine.Changed -= OnEngineChanged;
        _engine.Tick -= OnEngineTick;
        _engine.GroupApplied -= OnGroupApplied;
    }

    /// <summary>最小化到托盘时用于托盘提示文本。</summary>
    public string TrayToolTip
    {
        get
        {
            if (!HasWallpapers)
            {
                return "RandWall 园林 · 未添加壁纸";
            }

            return _engine.IsPaused
                ? "RandWall 园林 · 已暂停"
                : $"RandWall 园林 · 每 {IntervalText}轮换";
        }
    }

    // ---------------- 命令实现 ----------------

    public async Task AddFoldersAsync(IEnumerable<string> paths)
    {
        var changed = false;
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string normalized;
            try
            {
                normalized = WallpaperLibrary.NormalizeFolder(path);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"无效文件夹 {path}：{ex.Message}");
                continue;
            }

            if (!Directory.Exists(normalized))
            {
                continue;
            }

            if (!_settings.Folders.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                _settings.Folders.Add(normalized);
                changed = true;
            }
        }

        if (!changed)
        {
            return;
        }

        StatusMessage = string.Empty;
        ScheduleSave();
        await RescanAsync().ConfigureAwait(true);
    }

    private async Task RemoveFolderAsync(FolderItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        _settings.Folders.RemoveAll(f => string.Equals(f, item.Path, StringComparison.OrdinalIgnoreCase));
        ScheduleSave();
        await RescanAsync().ConfigureAwait(true);
    }

    public async Task RescanAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        BusyText = "正在扫描壁纸…";
        try
        {
            await _engine.RefreshLibraryAsync(force: true).ConfigureAwait(true);
            _engine.ResetPlaybackState();
            _thumbnails.Clear();
            RefreshAll(syncFolders: true);
            SyncScreenItems();
            await LoadThumbnailsAsync().ConfigureAwait(true);

            if (NeedsAspectIndex())
            {
                await EnsureAspectIndexAsync().ConfigureAwait(true);
            }
            else
            {
                _ = RefreshAspectIndexAsync();
            }

            if (_engine.CurrentGroup is null && _engine.HasContent && !_engine.IsPaused)
            {
                await _engine.ApplyNextAsync().ConfigureAwait(true);
            }

            UpdateMonitorCards();
            await UpdateMonitorPreviewsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Error("扫描壁纸失败", ex);
            StatusMessage = $"扫描失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>随机模式下重新抽取「下一组」预览。</summary>
    private void RerollNextPreview()
    {
        var preview = _engine.RerollNextGroup();
        if (preview is null)
        {
            StatusMessage = "还没有可用的下一组";
            return;
        }

        StatusMessage = string.Empty;
        UpdateMonitorCards();
    }

    private void SetMode(string? value)
    {
        var mode = string.Equals(value, "sequential", StringComparison.OrdinalIgnoreCase)
            ? PlaybackMode.Sequential
            : PlaybackMode.Random;

        if (_settings.Mode == mode)
        {
            return;
        }

        _settings.Mode = mode;
        OnPropertyChanged(nameof(IsSequential));
        OnPropertyChanged(nameof(IsRandom));
        OnPropertyChanged(nameof(ShowRerollButton));
        RerollNextCommand.RaiseCanExecuteChanged();
        ScheduleSave();
        _engine.OnSettingsChanged();
    }

    private void SetLayout(string? value)
    {
        var mode = string.Equals(value, "same", StringComparison.OrdinalIgnoreCase)
            ? MultiMonitorMode.SameOnAll
            : MultiMonitorMode.PerMonitor;

        if (_settings.MonitorMode == mode)
        {
            OnPropertyChanged(nameof(IsPerMonitor));
            OnPropertyChanged(nameof(IsSameOnAll));
            return;
        }

        _settings.MonitorMode = mode;

        if (mode == MultiMonitorMode.PerMonitor && _settings.Scale == WallpaperScale.Span)
        {
            _settings.Scale = WallpaperScale.Fill;
            _selectedScale = ScaleOptions.First(o => o.Value == WallpaperScale.Fill);
            OnPropertyChanged(nameof(SelectedScale));
        }

        OnPropertyChanged(nameof(IsPerMonitor));
        OnPropertyChanged(nameof(IsSameOnAll));
        NotifyScreenOverrideState();
        ApplyScreenSettings();
    }

    // ---------------- 屏幕设置实现 ----------------

    private void SetBlockKind(string? value)
    {
        var kind = value?.ToLowerInvariant() switch
        {
            "split" => BlockKind.Split,
            "grid" => BlockKind.Grid,
            _ => BlockKind.None,
        };

        if (_settings.BlockMode == kind)
        {
            // 点到的已经是当前项：重新推送一遍，纠正 ToggleButton 的本地切换
            NotifyBlockState();
            return;
        }

        _settings.BlockMode = kind;
        _settings.BlockCount = BlockLayout.ClampCount(kind, _settings.BlockCount);

        if (kind != BlockKind.None && _settings.Scale == WallpaperScale.Span)
        {
            _settings.Scale = WallpaperScale.Fill;
            _selectedScale = ScaleOptions.First(o => o.Value == WallpaperScale.Fill);
            OnPropertyChanged(nameof(SelectedScale));
            StatusMessage = "「跨屏」与分块互斥，已改为「填充」";
        }

        NotifyBlockState();
        ApplyScreenSettings();
    }

    /// <summary>屏幕相关设置变化：保存、通知界面并让引擎重新解析（不自动重新取图）。</summary>
    private void ApplyScreenSettings()
    {
        if (_suppressScreenApply)
        {
            return;
        }

        ScheduleSave();
        NotifyScreenSummary();
        NotifyBlockState();

        if (HasWallpapers)
        {
            _screenSettingsDirty = true;
            NotifyPendingState();
        }

        _engine.OnScreenSettingsChanged();
    }

    private void NotifyPendingState()
    {
        OnPropertyChanged(nameof(HasPendingScreenChanges));
        OnPropertyChanged(nameof(PendingScreenNote));
    }

    /// <summary>按当前设置增量刷新：保留仍然合格的图片，只补齐新增的块、替换不合适的那几张。</summary>
    private async Task RefreshScreenWallpaperAsync()
    {
        if (!HasWallpapers)
        {
            return;
        }

        try
        {
            await _engine.RefreshCurrentAsync().ConfigureAwait(true);

            if (_screenSettingsDirty)
            {
                _screenSettingsDirty = false;
                NotifyPendingState();
            }

            UpdateMonitorCards();
            await UpdateMonitorPreviewsAsync().ConfigureAwait(true);
            StatusMessage = "已按当前设置刷新壁纸";
        }
        catch (Exception ex)
        {
            AppLog.Error("刷新壁纸失败", ex);
            StatusMessage = $"刷新壁纸失败：{ex.Message}";
        }
    }

    private void OnScreenItemChanged() => ApplyScreenSettings();

    private void NotifyBlockState()
    {
        OnPropertyChanged(nameof(IsBlockNone));
        OnPropertyChanged(nameof(IsBlockSplit));
        OnPropertyChanged(nameof(IsBlockGrid));
        OnPropertyChanged(nameof(ShowBlockCount));
        OnPropertyChanged(nameof(BlockCountChoices));
        OnPropertyChanged(nameof(SelectedBlockCount));
        OnPropertyChanged(nameof(BlockSummary));
        OnPropertyChanged(nameof(BlockHint));
    }

    private void NotifyScreenSummary()
    {
        OnPropertyChanged(nameof(ScreenPageSummary));
        OnPropertyChanged(nameof(MonitorSummary));
        OnPropertyChanged(nameof(BlockSummary));
    }

    private void NotifyScreenOverrideState()
    {
        OnPropertyChanged(nameof(CanEditScreenOverrides));
        OnPropertyChanged(nameof(ScreenOverrideNote));

        foreach (var item in ScreenItems)
        {
            item.CanEdit = CanEditScreenOverrides;
        }
    }

    private void NotifyAspectHint()
    {
        OnPropertyChanged(nameof(AspectHint));
        OnPropertyChanged(nameof(HasAspectHint));
    }

    /// <summary>重新枚举显示器，并重建单屏设置列表。</summary>
    public async Task RefreshScreensAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        BusyText = "正在刷新显示器…";
        try
        {
            await _engine.RefreshMonitorsAsync().ConfigureAwait(true);
            SyncScreenItems();

            // 屏幕数量/分辨率可能变了：用当前这批图硬套新布局容易出现重复或不匹配，
            // 统一标记为待刷新，由「刷新壁纸」重新取图。
            if (_engine.CurrentGroup is not null && HasWallpapers)
            {
                _screenSettingsDirty = true;
                NotifyPendingState();
            }

            UpdateMonitorCards();
            await UpdateMonitorPreviewsAsync().ConfigureAwait(true);
            NotifyScreenSummary();
            NotifyScreenOverrideState();
            ScreenLayoutChanged?.Invoke(this, EventArgs.Empty);
            StatusMessage = _engine.Monitors.Count == 0
                ? "没有检测到显示器"
                : $"已识别 {_engine.Monitors.Count} 块屏幕";
        }
        catch (Exception ex)
        {
            AppLog.Error("刷新显示器失败", ex);
            StatusMessage = $"刷新显示器失败：{ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SyncScreenItems()
    {
        var monitors = _engine.Monitors;
        var sameList = ScreenItems.Count == monitors.Count;

        if (sameList)
        {
            for (var i = 0; i < monitors.Count; i++)
            {
                if (!string.Equals(ScreenItems[i].DeviceId, monitors[i].DeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    sameList = false;
                    break;
                }
            }
        }

        _suppressScreenApply = true;
        try
        {
            if (sameList)
            {
                for (var i = 0; i < monitors.Count; i++)
                {
                    ScreenItems[i].UpdateMonitor(monitors[i]);
                }
            }
            else
            {
                ScreenItems.Clear();
                foreach (var monitor in monitors)
                {
                    var model = ScreenLayoutResolver.EnsureOverride(_settings, monitor);
                    ScreenItems.Add(new ScreenSettingItemViewModel(
                        monitor, model, _settings, ScreenScaleOptions, OnScreenItemChanged));
                }
            }
        }
        finally
        {
            _suppressScreenApply = false;
        }

        OnPropertyChanged(nameof(HasScreenItems));
        SyncScreenTabs();
        ScheduleSave();
    }

    /// <summary>是否有任何屏幕开启比例匹配（决定启动/扫描时是否要等方向索引）。</summary>
    private bool NeedsAspectIndex()
    {
        if (_settings.AspectMatch)
        {
            return true;
        }

        foreach (var item in _settings.ScreenOverrides)
        {
            if (!item.FollowGlobal && item.AspectMatch == true)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>确保方向索引就绪（用于「取图之前」需要匹配的场景）。</summary>
    private async Task EnsureAspectIndexAsync()
    {
        if (_aspects.IsReady || _engine.Library.Files.Count == 0)
        {
            return;
        }

        await RefreshAspectIndexAsync().ConfigureAwait(true);
    }

    /// <summary>后台建立图片方向索引；建好后让引擎按新索引重算「下一组」。</summary>
    private async Task RefreshAspectIndexAsync()
    {
        try
        {
            await _aspects.RefreshAsync(_engine.Library.Files).ConfigureAwait(true);
            if (_aspects.IsReady)
            {
                _engine.OnAspectIndexReady();
                NotifyAspectHint();
                UpdateMonitorCards();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"建立图片方向索引失败：{ex.Message}");
        }
    }

    private void SelectPreviewTab(string? value)    {
        if (int.TryParse(value, out var index))
        {
            SelectedPreviewTab = index;
        }
    }

    private void SelectSection(string? value)
    {
        if (int.TryParse(value, out var index))
        {
            SelectedSection = Math.Clamp(index, 0, 3);
        }
    }

    private void SelectScreenTab(int index)
    {
        if (ScreenSettingsTab == Math.Clamp(index, 0, Math.Max(0, ScreenTabs.Count - 1)))
        {
            // 点到的已是当前页签：重新推送选中状态，纠正 ToggleButton 的本地切换
            SyncTabSelection();
            return;
        }

        ScreenSettingsTab = index;
    }

    private void SyncTabSelection()
    {
        for (var i = 0; i < ScreenTabs.Count; i++)
        {
            ScreenTabs[i].IsSelected = i == _screenSettingsTab;
            ScreenTabs[i].RefreshSelection();
        }

        for (var i = 0; i < ScreenItems.Count; i++)
        {
            ScreenItems[i].IsSelected = i + 1 == _screenSettingsTab;
        }
    }

    /// <summary>重建页签：全局 + 每块显示器；重建后尽量保持原来选中的那块屏幕。</summary>
    private void SyncScreenTabs()
    {
        var selectedDevice = _screenSettingsTab >= 1 && _screenSettingsTab - 1 < ScreenItems.Count
            ? ScreenItems[_screenSettingsTab - 1].DeviceId
            : null;

        ScreenTabs.Clear();
        ScreenTabs.Add(new ScreenTabViewModel("全局", 0, SelectScreenTab));

        for (var i = 0; i < ScreenItems.Count; i++)
        {
            ScreenTabs.Add(new ScreenTabViewModel(ScreenItems[i].Title, i + 1, SelectScreenTab)
            {
                DeviceId = ScreenItems[i].DeviceId,
            });
        }

        var index = 0;
        if (!string.IsNullOrEmpty(selectedDevice))
        {
            var match = ScreenTabs.FirstOrDefault(
                tab => string.Equals(tab.DeviceId, selectedDevice, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                index = match.Index;
            }
        }

        ScreenSettingsTab = Math.Min(index, Math.Max(0, ScreenTabs.Count - 1));
    }

    // ---------------- 更新检查 ----------------

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateChecking)
        {
            return;
        }

        _updateChecking = true;
        if (manual)
        {
            UpdateStatusText = "正在检查更新…";
        }

        OnPropertyChanged(nameof(IsUpdateChecking));
        CheckUpdateCommand.RaiseCanExecuteChanged();

        try
        {
            var result = await _updates.CheckAsync().ConfigureAwait(true);
            ApplyUpdateResult(result, manual);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"检查更新失败：{ex.Message}");
            if (manual)
            {
                UpdateStatusText = "检查失败，请稍后重试";
            }
        }
        finally
        {
            _updateChecking = false;
            OnPropertyChanged(nameof(IsUpdateChecking));
            CheckUpdateCommand.RaiseCanExecuteChanged();
        }
    }

    private void ApplyUpdateResult(UpdateCheckResult result, bool manual)
    {
        if (!result.Success)
        {
            if (result.NoRelease)
            {
                if (manual)
                {
                    UpdateStatusText = "GitHub 上还没有发布版本";
                }

                return;
            }

            if (manual)
            {
                UpdateStatusText = "检查失败，请检查网络后重试";
            }

            return;
        }

        _latestVersion = result.LatestVersion;
        _latestReleaseUrl = result.ReleaseUrl;

        if (!HasUpdate)
        {
            UpdateStatusText = $"已是最新版本 v{_updates.CurrentVersion}";
            NotifyUpdateState();
            return;
        }

        UpdateStatusText = IsUpdateIgnored
            ? $"发现新版本 v{_latestVersion} · 已忽略此版本"
            : $"发现新版本 v{_latestVersion}（当前 v{_updates.CurrentVersion}）";

        NotifyUpdateState();
    }

    private void IgnoreUpdate()
    {
        if (_latestVersion is null || !ShowUpdateBadge)
        {
            return;
        }

        _settings.IgnoredUpdateVersion = _latestVersion.ToString(3);
        ScheduleSave();
        UpdateStatusText = $"发现新版本 v{_latestVersion} · 已忽略此版本";
        NotifyUpdateState();
    }

    private bool IsVersionIgnored(Version version)
        => UpdateService.ParseVersion(_settings.IgnoredUpdateVersion) is { } ignored && ignored == version;

    private void NotifyUpdateState()
    {
        OnPropertyChanged(nameof(HasUpdate));
        OnPropertyChanged(nameof(IsUpdateIgnored));
        OnPropertyChanged(nameof(ShowUpdateBadge));
        IgnoreUpdateCommand.RaiseCanExecuteChanged();
    }

    private void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开链接：{ex.Message}";
        }
    }

    private void OpenDataFolder()
    {
        try
        {
            Directory.CreateDirectory(_settingsService.DataDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _settingsService.DataDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开配置目录：{ex.Message}";
        }
    }

    /// <summary>点预览卡片右上角按钮：单张直接定位文件，分块则弹窗列出每张图。</summary>
    private async Task OpenCardContentAsync(MonitorCardViewModel card)
    {
        var paths = card.BlockPaths;
        if (paths.Count <= 1)
        {
            OpenInExplorer(paths.Count > 0 ? paths[0] : card.Path);
            return;
        }

        var items = paths.Select(path => new BlockImageItemViewModel(path)).ToList();
        foreach (var item in items)
        {
            item.OpenCommand = new RelayCommand(() => OpenInExplorer(item.Path));
        }

        var viewModel = new BlockImagesViewModel(card.Title, $"{paths.Count} 块拼贴", items);
        var window = new BlockImagesWindow { DataContext = viewModel };

        _ = LoadBlockImagesAsync(items);

        var owner = GetOwnerWindow();
        if (owner is { IsVisible: true })
        {
            await window.ShowDialog(owner);
        }
        else
        {
            window.Show();
        }
    }

    private async Task LoadBlockImagesAsync(IReadOnlyList<BlockImageItemViewModel> items)
    {
        try
        {
            using var gate = new SemaphoreSlim(3);
            var tasks = items.Select(async item =>
            {
                await gate.WaitAsync().ConfigureAwait(true);
                try
                {
                    await item.LoadAsync(_thumbnails).ConfigureAwait(true);
                }
                finally
                {
                    gate.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载分块缩略图失败：{ex.Message}");
        }
    }

    private static Window? GetOwnerWindow()
        => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// <summary>在资源管理器中打开并选中图片。</summary>
    private void OpenInExplorer(string? path)
    {        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            StatusMessage = "图片文件不存在，可能已被移动或删除";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{path}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开资源管理器：{ex.Message}";
        }
    }

    /// <summary>在资源管理器中打开文件夹。</summary>
    private void OpenFolder(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            StatusMessage = "文件夹不存在或无法访问";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = folder,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusMessage = $"无法打开文件夹：{ex.Message}";
        }
    }

    private void ScheduleSave()
    {
        if (_suppressSettingsSync)
        {
            return;
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // ---------------- 引擎事件 ----------------

    private void OnEngineChanged(object? sender, EventArgs e)
    {
        RefreshAll(syncFolders: false);
        UpdateMonitorCards();
    }

    private void OnEngineTick(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(NextSwitchText));
        OnPropertyChanged(nameof(CountdownProgress));
        OnPropertyChanged(nameof(CountdownText));
        OnPropertyChanged(nameof(TrayToolTip));
    }

    private void OnGroupApplied(object? sender, WallpaperGroup group)
    {
        if (_screenSettingsDirty)
        {
            _screenSettingsDirty = false;
            NotifyPendingState();
        }

        // 每次切换都记下当前组，异常退出（没走正常关闭）后重启也能恢复
        _settings.LastGroupBlocks = group.ScreenBlocks
            .Select(block => block.ToList())
            .ToList();
        _settings.LastGroupPaths = group.FirstPaths.ToList();
        ScheduleSave();

        UpdateMonitorCards();
    }

    private void RefreshAll(bool syncFolders)
    {
        OnPropertyChanged(nameof(HasWallpapers));
        OnPropertyChanged(nameof(IsPaused));
        OnPropertyChanged(nameof(PlayStateText));
        OnPropertyChanged(nameof(PauseButtonText));
        OnPropertyChanged(nameof(PoolSummary));
        OnPropertyChanged(nameof(MonitorSummary));
        OnPropertyChanged(nameof(NextSwitchText));
        OnPropertyChanged(nameof(NextSwitchCaption));
        OnPropertyChanged(nameof(CountdownProgress));
        OnPropertyChanged(nameof(CountdownText));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(HasHint));
        OnPropertyChanged(nameof(ShowRerollButton));
        OnPropertyChanged(nameof(TrayToolTip));
        OnPropertyChanged(nameof(ScreenPageSummary));
        OnPropertyChanged(nameof(AspectHint));
        OnPropertyChanged(nameof(HasAspectHint));
        NotifyPendingState();

        if (syncFolders)
        {
            SyncFolders();
        }

        OnPropertyChanged(nameof(FolderSummary));
        OnPropertyChanged(nameof(HasFolders));
        RaiseCommandStates();
    }

    private void RaiseCommandStates()
    {
        NextCommand.RaiseCanExecuteChanged();
        PreviousCommand.RaiseCanExecuteChanged();
        TogglePauseCommand.RaiseCanExecuteChanged();
        RerollNextCommand.RaiseCanExecuteChanged();
        RefreshScreenWallpaperCommand.RaiseCanExecuteChanged();
    }

    private void SyncFolders()
    {
        var counts = _engine.Library.LastScan.FolderCounts;

        for (var i = Folders.Count - 1; i >= 0; i--)
        {
            if (!_settings.Folders.Contains(Folders[i].Path, StringComparer.OrdinalIgnoreCase))
            {
                Folders.RemoveAt(i);
            }
        }

        foreach (var folder in _settings.Folders)
        {
            var item = Folders.FirstOrDefault(f => string.Equals(f.Path, folder, StringComparison.OrdinalIgnoreCase));
            if (item is null)
            {
                var newItem = new FolderItemViewModel(folder);
                newItem.RemoveCommand = new RelayCommand(() => _ = RemoveFolderAsync(newItem));
                newItem.OpenCommand = new RelayCommand(() => OpenFolder(newItem.Path));
                item = newItem;
                Folders.Add(item);
            }

            item.Count = counts.TryGetValue(WallpaperLibrary.NormalizeFolder(folder), out var count) ? count : 0;
        }

        OnPropertyChanged(nameof(HasFolders));
    }

    private void UpdateMonitorCards()
    {
        var monitors = _engine.Monitors;
        var group = GetPreviewGroup();
        var blocks = group?.ScreenBlocks ?? (IReadOnlyList<IReadOnlyList<string>>)Array.Empty<string[]>();
        var isCurrent = _selectedPreviewTab == 0;

        if (monitors.Count == 0)
        {
            var block = BlockAt(blocks, 0);
            var source = block.Count > 0 ? block[0] : null;
            var preview = isCurrent ? PathAt(_engine.DisplayedPaths, 0) : null;

            if (MonitorCards.Count != 1)
            {
                MonitorCards.Clear();
                MonitorCards.Add(CreateDesktopCard(source, preview, block));
            }
            else
            {
                MonitorCards[0].UpdateMonitor("桌面", "默认显示器", 1920, 1080);
                MonitorCards[0].Update(source, preview, block.Count, block);
            }

            NotifyPreviewState();
            _ = UpdateMonitorPreviewsAsync();
            return;
        }

        if (MonitorCards.Count != monitors.Count)
        {
            MonitorCards.Clear();
            for (var i = 0; i < monitors.Count; i++)
            {
                var block = BlockAt(blocks, i);
                var source = block.Count > 0 ? block[0] : null;
                var preview = isCurrent ? PathAt(_engine.DisplayedPaths, i) : null;
                MonitorCards.Add(CreateCard(monitors[i], source, preview, block));
            }
        }
        else
        {
            for (var i = 0; i < monitors.Count; i++)
            {
                var monitor = monitors[i];
                var block = BlockAt(blocks, i);
                var source = block.Count > 0 ? block[0] : null;
                var preview = isCurrent ? PathAt(_engine.DisplayedPaths, i) : null;

                MonitorCards[i].UpdateMonitor(
                    monitor.DisplayName,
                    $"{monitor.ResolutionText} · {monitor.OrientationText}",
                    monitor.Width,
                    monitor.Height);
                MonitorCards[i].Update(source, preview, block.Count, block);
            }
        }

        NotifyPreviewState();
        _ = UpdateMonitorPreviewsAsync();

        if (!isCurrent && group is not null && _engine.UsesComposite)
        {
            _ = UpdateCompositePreviewsAsync(group);
        }
    }

    private void NotifyPreviewState()
    {
        OnPropertyChanged(nameof(HasMonitors));
        OnPropertyChanged(nameof(HasPreviewEmpty));
        OnPropertyChanged(nameof(PreviewEmptyText));
    }

    private MonitorCardViewModel CreateCard(
        MonitorInfo monitor,
        string? sourcePath,
        string? previewPath,
        IReadOnlyList<string> blockPaths)
    {
        var subtitle = $"{monitor.ResolutionText} · {monitor.OrientationText}";
        var card = new MonitorCardViewModel(monitor.DisplayName, subtitle, sourcePath);
        card.UpdateMonitor(monitor.DisplayName, subtitle, monitor.Width, monitor.Height);
        card.Update(sourcePath, previewPath, blockPaths.Count, blockPaths);
        card.OpenCommand = new RelayCommand(() => _ = OpenCardContentAsync(card));
        return card;
    }

    private MonitorCardViewModel CreateDesktopCard(
        string? sourcePath,
        string? previewPath,
        IReadOnlyList<string> blockPaths)
    {
        var card = new MonitorCardViewModel("桌面", "默认显示器", sourcePath);
        card.UpdateMonitor("桌面", "默认显示器", 1920, 1080);
        card.Update(sourcePath, previewPath, blockPaths.Count, blockPaths);
        card.OpenCommand = new RelayCommand(() => _ = OpenCardContentAsync(card));
        return card;
    }

    /// <summary>预览页签对应的壁纸组：每屏一个图片列表（分块时含多张）。</summary>
    private WallpaperGroup? GetPreviewGroup()
    {
        return _selectedPreviewTab switch
        {
            1 => _engine.PreviousGroup,
            2 => _engine.PeekNextGroup(),
            _ => _engine.CurrentGroup,
        };
    }

    private static IReadOnlyList<string> BlockAt(IReadOnlyList<IReadOnlyList<string>> blocks, int index)
    {
        if (blocks.Count == 0)
        {
            return Array.Empty<string>();
        }

        return blocks[Math.Min(Math.Max(0, index), blocks.Count - 1)];
    }

    private static string? PathAt(IReadOnlyList<string> paths, int index)
        => index >= 0 && index < paths.Count ? paths[index] : null;

    public bool HasMonitors => MonitorCards.Count > 0;

    /// <summary>「上一组 / 下一组」按当前配置渲染预览；内容没变时不重复渲染。</summary>
    private async Task UpdateCompositePreviewsAsync(WallpaperGroup group)
    {
        var profiles = _engine.ScreenProfiles;
        if (profiles.Count == 0 || group.ScreenBlocks.Count == 0)
        {
            return;
        }

        var key = string.Join("|", profiles.Select(p => $"{p.Monitor.Width}x{p.Monitor.Height}:{p.Summary}"))
                  + "#" + _selectedPreviewTab
                  + "#" + string.Join(";", group.ScreenBlocks.Select(block => string.Join(",", block)));

        if (string.Equals(key, _screenPreviewKey, StringComparison.Ordinal))
        {
            return;
        }

        _screenPreviewKey = key;

        for (var i = 0; i < profiles.Count && i < MonitorCards.Count; i++)
        {
            var block = BlockAt(group.ScreenBlocks, i);
            if (block.Count <= 1)
            {
                continue;
            }

            var monitor = profiles[i].Monitor;

            try
            {
                var path = await _composer
                    .RenderPreviewAsync(monitor, profiles[i].Layout, profiles[i].Scale, block, 640)
                    .ConfigureAwait(true);

                if (!string.IsNullOrEmpty(path))
                {
                    MonitorCards[i].Update(MonitorCards[i].Path, path, block.Count, block);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"生成预览合成图失败：{ex.Message}");
            }
        }

        await UpdateMonitorPreviewsAsync().ConfigureAwait(true);
    }

    private async Task UpdateMonitorPreviewsAsync()
    {
        try
        {
            var cards = MonitorCards.ToArray();
            using var semaphore = new SemaphoreSlim(3);
            var tasks = cards.Select(async card =>
            {
                await semaphore.WaitAsync().ConfigureAwait(true);
                try
                {
                    await card.LoadPreviewAsync(_thumbnails).ConfigureAwait(true);
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"加载当前壁纸预览失败：{ex.Message}");
        }
    }

    private async Task LoadThumbnailsAsync()
    {
        _thumbnailCts?.Cancel();
        _thumbnailCts = new CancellationTokenSource();
        var token = _thumbnailCts.Token;

        var files = _engine.Library.Files;
        var sample = Sample(files, ThumbnailSampleCount);

        var sameAsBefore = Thumbnails.Count == sample.Count
                           && Thumbnails.Select(t => t.Path).SequenceEqual(sample, StringComparer.OrdinalIgnoreCase);

        if (sameAsBefore)
        {
            return;
        }

        Thumbnails.Clear();
        foreach (var path in sample)
        {
            Thumbnails.Add(new ThumbnailItemViewModel(path));
        }

        OnPropertyChanged(nameof(HasThumbnails));
        OnPropertyChanged(nameof(ThumbnailSummary));

        if (Thumbnails.Count == 0)
        {
            return;
        }

        IsLoadingThumbnails = true;
        try
        {
            using var semaphore = new SemaphoreSlim(3);
            var tasks = Thumbnails.Select(async item =>
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                await semaphore.WaitAsync(token).ConfigureAwait(true);
                try
                {
                    if (!token.IsCancellationRequested)
                    {
                        await item.LoadAsync(_thumbnails).ConfigureAwait(true);
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // 被新的扫描取消
        }
        finally
        {
            IsLoadingThumbnails = false;
        }
    }

    private static List<string> Sample(IReadOnlyList<string> files, int count)
    {
        if (files.Count == 0)
        {
            return new List<string>();
        }

        if (files.Count <= count)
        {
            return files.ToList();
        }

        var step = (double)files.Count / count;
        var result = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            result.Add(files[(int)(i * step)]);
        }

        return result;
    }

    private static string FormatSpan(TimeSpan span)
    {
        if (span.TotalDays >= 1)
        {
            return $"{(int)span.TotalDays} 天 {span.Hours:00}:{span.Minutes:00}";
        }

        if (span.TotalHours >= 1)
        {
            return $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}";
        }

        return $"{span.Minutes:00}:{span.Seconds:00}";
    }
}
