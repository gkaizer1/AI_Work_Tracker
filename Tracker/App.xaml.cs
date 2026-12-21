using System.Windows;

namespace AIWorkTracker;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try { new MainWindow(new WorkStore()).Show(); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Could not open AI Work Tracker", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
