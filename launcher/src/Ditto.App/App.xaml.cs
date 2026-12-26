using Ditto.App.ViewModels;
using Microsoft.UI.Xaml;

namespace Ditto.App;

public partial class App : Application
{
    public static MainViewModel ViewModel { get; } = new();
    public static MainWindow? MainWindowInstance { get; private set; }

    public App()
    {
        UnhandledException += (_, e) =>
        {
            var logPath = Path.Combine(AppContext.BaseDirectory, "ditto-startup-error.log");
            File.WriteAllText(logPath, $"{e.Message}\n{e.Exception}\n");
        };
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        var forceOobe = cmdArgs.Any(a => string.Equals(a, "--oobe", StringComparison.OrdinalIgnoreCase));
        var previewUpdate = cmdArgs.Any(a => string.Equals(a, "--preview-update", StringComparison.OrdinalIgnoreCase));
        MainWindowInstance = new MainWindow(ViewModel, forceOobe, previewUpdate);
        MainWindowInstance.Activate();
    }
}
