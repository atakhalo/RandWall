using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RandWall.Models;
using RandWall.ViewModels;

namespace RandWall.Views;

public partial class ScreenView : UserControl
{
    private MainViewModel? _viewModel;

    public ScreenView()
    {
        InitializeComponent();

        if (LayoutCanvas is not null)
        {
            LayoutCanvas.SizeChanged += (_, _) => RebuildLayout();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel is not null)
        {
            _viewModel.ScreenLayoutChanged -= OnScreenLayoutChanged;
        }

        _viewModel = DataContext as MainViewModel;

        if (_viewModel is not null)
        {
            _viewModel.ScreenLayoutChanged += OnScreenLayoutChanged;
        }

        RebuildLayout();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.ScreenLayoutChanged -= OnScreenLayoutChanged;
            _viewModel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnScreenLayoutChanged(object? sender, EventArgs e) => RebuildLayout();

    /// <summary>按系统里的显示器坐标，在卡片里画一张相对位置示意图。</summary>
    private void RebuildLayout()
    {
        if (LayoutCanvas is null)
        {
            return;
        }

        LayoutCanvas.Children.Clear();

        var monitors = _viewModel?.Monitors;
        if (monitors is null || monitors.Count == 0)
        {
            return;
        }

        var width = LayoutCanvas.Bounds.Width;
        var height = LayoutCanvas.Bounds.Height;
        if (width < 4 || height < 4)
        {
            return;
        }

        var minX = monitors.Min(m => m.Left);
        var minY = monitors.Min(m => m.Top);
        var maxX = monitors.Max(m => m.Right);
        var maxY = monitors.Max(m => m.Bottom);
        var totalWidth = Math.Max(1, maxX - minX);
        var totalHeight = Math.Max(1, maxY - minY);

        var scale = Math.Min((width - 6) / totalWidth, (height - 6) / totalHeight);
        if (scale <= 0)
        {
            return;
        }

        var offsetX = (width - totalWidth * scale) / 2;
        var offsetY = (height - totalHeight * scale) / 2;

        foreach (var monitor in monitors)
        {
            var left = offsetX + (monitor.Left - minX) * scale;
            var top = offsetY + (monitor.Top - minY) * scale;
            var w = Math.Max(26, monitor.Width * scale);
            var h = Math.Max(26, monitor.Height * scale);

            var border = new Border
            {
                Width = w,
                Height = h,
                Background = new SolidColorBrush(Color.Parse("#16241D")),
                BorderBrush = new SolidColorBrush(Color.Parse("#2F6A50")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = BuildLabel(monitor, h >= 46 && w >= 74),
            };

            Canvas.SetLeft(border, left);
            Canvas.SetTop(border, top);
            LayoutCanvas.Children.Add(border);
        }
    }

    private static Control BuildLabel(MonitorInfo monitor, bool showDetails)
    {
        var panel = new StackPanel
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Spacing = 1,
        };

        panel.Children.Add(new TextBlock
        {
            Text = monitor.DisplayName,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.Parse("#DEEBE3")),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        });

        if (showDetails)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"{monitor.ResolutionText} · {monitor.OrientationText}",
                FontSize = 9,
                Foreground = new SolidColorBrush(Color.Parse("#7F9588")),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            });
        }

        return panel;
    }
}
