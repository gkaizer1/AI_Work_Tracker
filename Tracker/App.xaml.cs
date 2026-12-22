using System.Windows;

namespace AIWorkTracker;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var window = new MainWindow(new WorkStore());
            window.Show();
            if (e.Args.Contains("--tray"))
                Dispatcher.InvokeAsync(() => window.TryAction(window.HideToTray),
                    System.Windows.Threading.DispatcherPriority.Loaded);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Could not open AI Work Tracker", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
