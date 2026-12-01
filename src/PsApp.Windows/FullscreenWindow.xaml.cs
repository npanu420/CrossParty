using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PsApp.Windows;

/// <summary>Video only, fullscreen on the main window's monitor. Esc, F or double click to exit.</summary>
public sealed partial class FullscreenWindow : Window
{
    private readonly DispatcherTimer _hideHint = new() { Interval = TimeSpan.FromSeconds(2.5) };

    public FullscreenWindow(Window owner)
    {
        InitializeComponent();
        HintText.Text = Loc.IsItalian ? "Esc o doppio clic per uscire" : "Esc or double-click to exit";
        // Open on the same monitor as the main window.
        WindowState = WindowState.Normal;
        Left = owner.Left + 10; Top = owner.Top + 10;
        Loaded += (_, _) => { WindowState = WindowState.Maximized; Activate(); ShowHint(); };
        _hideHint.Tick += (_, _) =>
        {
            _hideHint.Stop();
            HintBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(400)));
            Cursor = Cursors.None;
        };
    }

    public void SetSource(WriteableBitmap? bitmap) => VideoImage.Source = bitmap;

    private void ShowHint()
    {
        HintBorder.BeginAnimation(OpacityProperty, null);
        HintBorder.Opacity = 1;
        Cursor = Cursors.Arrow;
        _hideHint.Stop(); _hideHint.Start();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e) => ShowHint();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape or Key.F) Close();
    }

    private void Window_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Close();
}
