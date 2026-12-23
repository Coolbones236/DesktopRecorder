using System.Windows;

namespace DesktopRecorder;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        _singleInstanceMutex = new Mutex(true, @"Local\LiteCapture_DesktopRecorder_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "LiteCapture Desktop Recorder is already running (check your Windows System Tray near the clock).",
                "LiteCapture Already Running",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch
        {
            // Ignore mutex cleanup if not owned
        }

        base.OnExit(e);
    }
}
