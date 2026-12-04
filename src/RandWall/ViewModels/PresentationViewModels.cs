using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Media.Imaging;
using RandWall.Helpers;
using RandWall.Services;

namespace RandWall.ViewModels;

/// <summary>缩略图墙中的一张图片。</summary>
public sealed class ThumbnailItemViewModel : ObservableObject
{
    private Bitmap? _image;

    public ThumbnailItemViewModel(string path)
    {
        Path = path;
    }

    public string Path { get; }

    public string FileName => System.IO.Path.GetFileName(Path);

    public string FolderName
    {
        get
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            return dir is null ? string.Empty : System.IO.Path.GetFileName(dir);
        }
    }

    public Bitmap? Image
    {
        get => _image;
        private set
        {
            if (SetProperty(ref _image, value))
            {
                OnPropertyChanged(nameof(HasImage));
            }
        }
    }

    public bool HasImage => _image is not null;

    public async Task LoadAsync(ThumbnailService thumbnails)
    {
        if (_image is not null)
        {
            return;
        }

        var bitmap = await thumbnails.LoadAsync(Path, 320).ConfigureAwait(true);
        if (bitmap is not null)
        {
            Image = bitmap;
        }
    }
}

/// <summary>“当前壁纸”里的一块显示器卡片。</summary>
public sealed class MonitorCardViewModel : ObservableObject
{
    /// <summary>卡片固定高度；宽度按屏幕宽高比推算，竖屏显示为窄卡片。</summary>
    public const double CardHeight = 160;

    private const double MinCardWidth = 96;
    private const double MaxCardWidth = 360;

    private Bitmap? _preview;
    private string _title;
    private string _subtitle = string.Empty;
    private string _fileName;
    private string? _path;
    private string? _previewPath;
    private IReadOnlyList<string> _blockPaths = Array.Empty<string>();
    private int _blockCount = 1;
    private double _cardWidth = 288;

    public MonitorCardViewModel(string title, string subtitle, string? path)
    {
        _title = title;
        Subtitle = subtitle;
        _path = path;
        _previewPath = path;
        _fileName = path is null ? "未设置" : System.IO.Path.GetFileName(path);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        private set => SetProperty(ref _subtitle, value);
    }

    /// <summary>按屏幕宽高比算出的卡片宽度（竖屏更窄）。</summary>
    public double CardWidth
    {
        get => _cardWidth;
        private set => SetProperty(ref _cardWidth, value);
    }

    /// <summary>源图路径（用于显示文件名与「在资源管理器中打开」）。</summary>
    public string? Path
    {
        get => _path;
        private set => SetProperty(ref _path, value);
    }

    public string FileName
    {
        get => _fileName;
        private set => SetProperty(ref _fileName, value);
    }

    /// <summary>本屏由几块拼贴（1 表示单张）。</summary>
    public int BlockCount
    {
        get => _blockCount;
        private set
        {
            if (SetProperty(ref _blockCount, value))
            {
                OnPropertyChanged(nameof(IsBlocked));
                OnPropertyChanged(nameof(BlockCountText));
            }
        }
    }

    /// <summary>是否为多块拼贴（卡片标题处显示「N 块」）。</summary>
    public bool IsBlocked => _blockCount > 1;

    public string BlockCountText => $"{_blockCount} 块";

    /// <summary>这屏由哪些源图拼成（分块时多张），用于弹窗里逐张打开。</summary>
    public IReadOnlyList<string> BlockPaths => _blockPaths;

    public Bitmap? Preview
    {
        get => _preview;
        private set
        {
            if (SetProperty(ref _preview, value))
            {
                OnPropertyChanged(nameof(HasPreview));
            }
        }
    }

    public bool HasPreview => _preview is not null;

    public bool HasPath => !string.IsNullOrEmpty(_path);

    /// <summary>由 MainViewModel 注入的「在资源管理器中打开」命令。</summary>
    public ICommand? OpenCommand { get; set; }

    /// <summary>刷新显示器信息：名称、分辨率/方向文字，并按宽高比重算卡片宽度。</summary>
    public void UpdateMonitor(string title, string subtitle, int pixelWidth, int pixelHeight)
    {
        Title = title;
        Subtitle = subtitle;

        var aspect = pixelWidth > 0 && pixelHeight > 0
            ? pixelWidth / (double)pixelHeight
            : 16 / 9.0;

        CardWidth = Math.Clamp(CardHeight * aspect, MinCardWidth, MaxCardWidth);
    }

    /// <summary>单张壁纸：预览图与源图相同。</summary>
    public void UpdatePath(string? path) => Update(path, path, 1);

    /// <summary>
    /// 更新卡片：<paramref name="sourcePath"/> 用于显示文件名与打开位置，
    /// <paramref name="previewPath"/> 用于缩略图（分块时是合成后的成品图），
    /// <paramref name="blockPaths"/> 是这屏拼贴用到的全部源图。
    /// </summary>
    public void Update(
        string? sourcePath,
        string? previewPath,
        int blockCount,
        IReadOnlyList<string>? blockPaths = null)
    {
        var effectivePreview = string.IsNullOrEmpty(previewPath) ? sourcePath : previewPath;
        var fileChanged = !string.Equals(_previewPath, effectivePreview, StringComparison.OrdinalIgnoreCase);
        var sourceChanged = !string.Equals(_path, sourcePath, StringComparison.OrdinalIgnoreCase);

        _blockPaths = blockPaths
            ?? (sourcePath is null ? Array.Empty<string>() : new[] { sourcePath });

        if (!fileChanged && !sourceChanged && _blockCount == blockCount)
        {
            return;
        }

        if (sourceChanged)
        {
            Path = sourcePath;
            _fileName = sourcePath is null ? "未设置" : System.IO.Path.GetFileName(sourcePath);
            OnPropertyChanged(nameof(FileName));
            OnPropertyChanged(nameof(HasPath));
        }

        BlockCount = blockCount;
        _previewPath = effectivePreview;

        if (fileChanged)
        {
            Preview = null;
            OnPropertyChanged(nameof(Preview));
        }
    }

    public async Task LoadPreviewAsync(ThumbnailService thumbnails)
    {
        var source = _previewPath ?? _path;
        if (string.IsNullOrEmpty(source) || _preview is not null)
        {
            return;
        }

        var bitmap = await thumbnails.LoadAsync(source, 640).ConfigureAwait(true);
        if (bitmap is not null)
        {
            Preview = bitmap;
        }
    }
}

/// <summary>分块弹窗里的一张源图。</summary>
public sealed class BlockImageItemViewModel : ObservableObject
{
    private Bitmap? _image;

    public BlockImageItemViewModel(string path)
    {
        Path = path;
    }

    public string Path { get; }

    public string FileName => System.IO.Path.GetFileName(Path);

    public string SavePath => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    public Bitmap? Image
    {
        get => _image;
        private set
        {
            if (SetProperty(ref _image, value))
            {
                OnPropertyChanged(nameof(HasImage));
            }
        }
    }

    public bool HasImage => _image is not null;

    /// <summary>由 MainViewModel 注入的「在资源管理器中打开」命令。</summary>
    public ICommand? OpenCommand { get; set; }

    public async Task LoadAsync(ThumbnailService thumbnails)
    {
        if (_image is not null)
        {
            return;
        }

        var bitmap = await thumbnails.LoadAsync(Path, 320).ConfigureAwait(true);
        if (bitmap is not null)
        {
            Image = bitmap;
        }
    }
}

/// <summary>分块弹窗的数据：某一屏拼贴用到的全部源图。</summary>
public sealed class BlockImagesViewModel
{
    public BlockImagesViewModel(string title, string subtitle, IReadOnlyList<BlockImageItemViewModel> items)
    {
        Title = title;
        Subtitle = subtitle;
        Items = items;
    }

    public string Title { get; }

    public string Subtitle { get; }

    public IReadOnlyList<BlockImageItemViewModel> Items { get; }
}
