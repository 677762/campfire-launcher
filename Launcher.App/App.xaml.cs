using System.Windows;
using System.Threading;

namespace Campfire;

public partial class App : Application
{
    private Mutex? instanceLock;
    protected override void OnStartup(StartupEventArgs e)
    {
        instanceLock = new Mutex(true, @"Local\CampfireLauncher-Windows", out var first);
        if (!first)
        {
            MessageBox.Show("篝火营地已经打开。", "篝火营地");
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instanceLock?.Dispose();
        base.OnExit(e);
    }
}
