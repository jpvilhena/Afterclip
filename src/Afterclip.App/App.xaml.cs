using System.Linq;
using System.Threading;
using System.Windows;

namespace Afterclip.App;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(true, @"Local\Afterclip", out bool first);
        if (!first)
        {
            Shutdown();
            return;
        }

        var window = new SettingsWindow();
        MainWindow = window;
        if (!(e.Args.Contains("--signin") && window.StartFromSignIn()))
            window.Show();
        _ = window.CheckForUpdatesAsync(manual: false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}
