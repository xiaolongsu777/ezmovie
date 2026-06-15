using Microsoft.UI.Xaml;
using System.Text;

namespace ezmovie.App;

public partial class App : Application
{
    private Window? _window;
    private static readonly string StartupLogPath = Path.Combine(AppContext.BaseDirectory, "startup.log");

    public App()
    {
        RegisterGlobalExceptionHandlers();
        Log("App constructor start");

        try
        {
            InitializeComponent();
            Log("App constructor completed");
        }
        catch (Exception ex)
        {
            Log($"App constructor failed: {ex}");
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Log("OnLaunched start");

        try
        {
            _window = new MainWindow();
            Log("MainWindow constructed");
            _window.Activate();
            Log("MainWindow activated");
        }
        catch (Exception ex)
        {
            Log($"OnLaunched failed: HResult=0x{ex.HResult:X8}; {ex}");
            throw;
        }
    }

    private void RegisterGlobalExceptionHandlers()
    {
        UnhandledException += (_, e) =>
        {
            Log($"Application.UnhandledException: {e.Exception}");
        };

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log($"AppDomain.UnhandledException: {e.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log($"TaskScheduler.UnobservedTaskException: {e.Exception}");
        };
    }

    private static void Log(string message)
    {
        try
        {
            var line = $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}";
            File.AppendAllText(StartupLogPath, line, Encoding.UTF8);
        }
        catch
        {
            // Avoid surfacing logging failures during startup.
        }
    }
}
