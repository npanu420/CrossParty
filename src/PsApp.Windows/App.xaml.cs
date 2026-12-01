using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PsApp.Windows;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(ApplyDarkTitleBar));
        if (Array.Exists(e.Args, arg => arg == "--session-log"))
        {
            if (SessionLog.Start() is null)
                MessageBox.Show("Impossibile aprire il log della sessione.", "Party Viewer");
            DispatcherUnhandledException += (_, args) => SessionLog.Write("errore WPF", args.Exception.ToString());
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                SessionLog.Write("errore processo", args.ExceptionObject.ToString() ?? "");
            TaskScheduler.UnobservedTaskException += (_, args) =>
                SessionLog.Write("errore task", args.Exception.ToString());
        }
        base.OnStartup(e);
    }

    private static void ApplyDarkTitleBar(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Window { WindowStyle: not WindowStyle.None } window || SystemParameters.HighContrast) return;
        var handle = new WindowInteropHelper(window).Handle;
        var dark = 1;
        if (DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, 19, ref dark, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    protected override void OnExit(ExitEventArgs e)
    {
        SessionLog.Write("app", $"Uscita codice={e.ApplicationExitCode}");
        SessionLog.Stop();
        base.OnExit(e);
    }
}
