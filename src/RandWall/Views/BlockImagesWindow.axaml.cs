using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace RandWall.Views;

public partial class BlockImagesWindow : Window
{
    public BlockImagesWindow()
    {
        InitializeComponent();
    }

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        BeginMoveDrag(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
