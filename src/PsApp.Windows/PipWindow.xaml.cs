using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace PsApp.Windows;

/// <summary>Small always-on-top window that mirrors the main video frame.</summary>
public sealed partial class PipWindow : Window
{
    public event Action? RequestClose;

    public PipWindow() => InitializeComponent();

    public void SetSource(WriteableBitmap? bitmap) => VideoImage.Source = bitmap;

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => RequestClose?.Invoke();
}
