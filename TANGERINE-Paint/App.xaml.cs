using System.IO;
using System.Windows;

namespace TANGERINE_Paint;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        LanguageManager.InitializeFromSystem();
        base.OnStartup(e);
        var window = new MainWindow(); MainWindow = window;
        if (e.Args.FirstOrDefault() is { } path && string.Equals(Path.GetExtension(path), ".tpp", StringComparison.OrdinalIgnoreCase))
        {
            async void Open(object sender, RoutedEventArgs args)
            {
                window.Loaded -= Open; await window.OpenStartupProject(path);
            }
            window.Loaded += Open;
        }
        window.Show();
    }
}
