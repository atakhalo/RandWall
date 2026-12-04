using System;
using System.Collections.Generic;
using System.Linq;
using RandWall.Helpers;
using RandWall.Models;

namespace RandWall.ViewModels;

/// <summary>屏幕页的页签：全局或某块显示器。</summary>
public sealed class ScreenTabViewModel : ObservableObject
{
    private bool _isSelected;

    public ScreenTabViewModel(string title, int index, Action<int> select)
    {
        Title = title;
        Index = index;
        SelectCommand = new RelayCommand(() => select(index));
    }

    public string Title { get; }

    public int Index { get; }

    /// <summary>显示器设备路径，用于重建页签后恢复选中。</summary>
    public string? DeviceId { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>强制通知一次选中状态（点了已选中的页签时纠正 ToggleButton 的本地切换）。</summary>
    public void RefreshSelection() => OnPropertyChanged(nameof(IsSelected));

    public RelayCommand SelectCommand { get; }
}

/// <summary>屏幕页里一块显示器的设置条目（可跟随全局，也可独立设置）。</summary>
public sealed class ScreenSettingItemViewModel : ObservableObject
{
    private readonly ScreenOverride _model;
    private readonly AppSettings _settings;
    private readonly Action _changed;

    private MonitorInfo _monitor;
    private ScaleOption _selectedScale;
    private BlockKind _blockKind;
    private int _blockCount;
    private bool _followGlobal;
    private bool _aspectMatch;
    private bool _canEdit = true;
    private bool _isSelected;

    public ScreenSettingItemViewModel(
        MonitorInfo monitor,
        ScreenOverride model,
        AppSettings settings,
        IReadOnlyList<ScaleOption> scaleOptions,
        Action changed)
    {
        _monitor = monitor;
        _model = model;
        _settings = settings;
        _changed = changed;

        ScaleOptions = scaleOptions;
        _followGlobal = model.FollowGlobal;
        _selectedScale = scaleOptions.FirstOrDefault(o => o.Value == (model.Scale ?? settings.Scale))
                         ?? scaleOptions[0];
        _aspectMatch = model.AspectMatch ?? settings.AspectMatch;
        _blockKind = model.BlockKind ?? settings.BlockMode;
        _blockCount = BlockLayout.ClampCount(_blockKind, model.BlockCount ?? settings.BlockCount);

        SetBlockKindCommand = new RelayCommand<string>(SetBlockKind);
    }

    public string DeviceId => _monitor.DeviceId;

    public string Title => _monitor.DisplayName;

    public string Subtitle => $"{_monitor.ResolutionText} · {_monitor.OrientationText}";

    public bool IsPortrait => _monitor.IsPortrait;

    /// <summary>「全部相同」模式下不允许单屏覆盖。</summary>
    public bool CanEdit
    {
        get => _canEdit;
        set => SetProperty(ref _canEdit, value);
    }

    /// <summary>当前是否选中这一屏（由页签决定）。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    /// <summary>跟随全局时该屏不做任何覆盖。</summary>
    public bool FollowGlobal
    {
        get => _followGlobal;
        set
        {
            if (!SetProperty(ref _followGlobal, value))
            {
                return;
            }

            _model.FollowGlobal = value;
            if (!value)
            {
                // 切到自定义时，把当前看到的值作为基线写进覆盖，避免立刻跳变
                PersistAll();
            }

            OnPropertyChanged(nameof(IsCustom));
            NotifySummary();
            _changed();
        }
    }

    public bool IsCustom => !_followGlobal;

    public IReadOnlyList<ScaleOption> ScaleOptions { get; }

    public ScaleOption SelectedScale
    {
        get => _selectedScale;
        set
        {
            if (value is null || ReferenceEquals(value, _selectedScale))
            {
                return;
            }

            if (!SetProperty(ref _selectedScale, value))
            {
                return;
            }

            _model.Scale = value.Value;
            NotifySummary();
            _changed();
        }
    }

    public bool AspectMatch
    {
        get => _aspectMatch;
        set
        {
            if (!SetProperty(ref _aspectMatch, value))
            {
                return;
            }

            _model.AspectMatch = value;
            NotifySummary();
            _changed();
        }
    }

    public bool IsBlockNone => _blockKind == BlockKind.None;

    public bool IsBlockSplit => _blockKind == BlockKind.Split;

    public bool IsBlockGrid => _blockKind == BlockKind.Grid;

    /// <summary>分块方式切换按钮。</summary>
    public RelayCommand<string> SetBlockKindCommand { get; }

    public IReadOnlyList<int> BlockCountChoices => BlockLayout.CountChoices(_blockKind);

    public bool ShowBlockCount => _blockKind != BlockKind.None;

    public int SelectedBlockCount
    {
        get => _blockCount;
        set
        {
            // ComboBox 在 ItemsSource 重建时会先写入 0，这里忽略这类占位值
            if (value <= 0)
            {
                return;
            }

            var clamped = BlockLayout.ClampCount(_blockKind, value);
            if (!SetProperty(ref _blockCount, clamped))
            {
                return;
            }

            _model.BlockCount = clamped;
            NotifySummary();
            _changed();
        }
    }

    /// <summary>例如「填充 · 横向匹配 · 网格 2×2」或「跟随全局」。</summary>
    public string Summary
    {
        get
        {
            if (_followGlobal)
            {
                return "跟随全局";
            }

            var parts = new List<string> { _selectedScale.Label };
            if (_aspectMatch)
            {
                parts.Add(IsPortrait ? "纵向匹配" : "横向匹配");
            }

            if (_blockKind != BlockKind.None)
            {
                parts.Add(BlockLayout.Describe(_blockKind, _blockCount));
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>显示器列表刷新后同步展示信息（保留用户的选择）。</summary>
    public void UpdateMonitor(MonitorInfo monitor)
    {
        _monitor = monitor;
        _model.Label = monitor.DisplayName;
        _model.LastSize = monitor.ResolutionText;
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(IsPortrait));
    }

    private void SetBlockKind(string? value)
    {
        var kind = value?.ToLowerInvariant() switch
        {
            "split" => BlockKind.Split,
            "grid" => BlockKind.Grid,
            _ => BlockKind.None,
        };

        if (_blockKind == kind)
        {
            NotifyBlockState();
            return;
        }

        _blockKind = kind;
        _blockCount = BlockLayout.ClampCount(kind, _blockCount);
        _model.BlockKind = kind;
        _model.BlockCount = _blockCount;

        NotifyBlockState();
        NotifySummary();
        _changed();
    }

    private void NotifyBlockState()
    {
        OnPropertyChanged(nameof(IsBlockNone));
        OnPropertyChanged(nameof(IsBlockSplit));
        OnPropertyChanged(nameof(IsBlockGrid));
        OnPropertyChanged(nameof(BlockCountChoices));
        OnPropertyChanged(nameof(ShowBlockCount));
        OnPropertyChanged(nameof(SelectedBlockCount));
    }

    private void PersistAll()
    {
        _model.Scale = _selectedScale.Value;
        _model.AspectMatch = _aspectMatch;
        _model.BlockKind = _blockKind;
        _model.BlockCount = _blockCount;
    }

    private void NotifySummary()
    {
        OnPropertyChanged(nameof(Summary));
    }
}
