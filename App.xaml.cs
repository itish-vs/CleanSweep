using System.Windows;
using CleanSweep.Services;

namespace CleanSweep;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 1 && e.Args[0] is MemoryService.TrimArgument or MemoryService.StandbyArgument)
        {
            Shutdown(MemoryService.ExecuteNative(e.Args[0] == MemoryService.TrimArgument
                ? MemoryAction.TrimWorkingSets : MemoryAction.PurgeStandby));
            return;
        }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }
}
