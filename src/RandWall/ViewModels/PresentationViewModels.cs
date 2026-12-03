using System;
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
    private Bitmap? _preview;
    private string _fileName;
    private string? _path;
    private string? _previewPath;
    private int _blockCount = 1;

    public MonitorCardViewModel(string title, string subtitle, string? path)
    {
        Title = title;
        Subtitle = subtitle;
        _path = path;
        _previewPath = path;
        _fileName = path is null ? "未设置" : System.IO.Path.GetFileName(path);
    }

    public string Title { get; }

    public string Subtitle { get; }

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

    /// <summary>单张壁纸：预览图与源图相同。</summary>
    public void UpdatePath(string? path) => Update(path, path, 1);

    /// <summary>
    /// 更新卡片：<paramref name="sourcePath"/> 用于显示文件名与打开位置，
    /// <paramref name="previewPath"/> 用于缩略图（分块时是合成后的成品图）。
    /// </summary>
    public void Update(string? sourcePath, string? previewPath, int blockCount)
    {
        var effectivePreview = string.IsNullOrEmpty(previewPath) ? sourcePath : previewPath;
        var fileChanged = !string.Equals(_previewPath, effectivePreview, StringComparison.OrdinalIgnoreCase);
        var sourceChanged = !string.Equals(_path, sourcePath, StringComparison.OrdinalIgnoreCase);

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
