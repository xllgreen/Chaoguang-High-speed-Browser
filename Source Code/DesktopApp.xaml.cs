using Microsoft.UI.Xaml;
using System.Text;

namespace Chaoguang.Desktop;

public partial class App : Application
{
    private Window window;
    public static IntPtr CurrentWindowHandle { get; private set; }

    public App()
    {
        try { System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2); } catch { }
        AppLanguage.LoadFromPreferences();
        InitializeComponent();
        UnhandledException += (_, e) => LogException("Application.UnhandledException", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogException("AppDomain.UnhandledException", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => LogException("TaskScheduler.UnobservedTaskException", e.Exception);
    }

    internal static void LogException(string source, Exception exception)
    {
        try
        {
            var text = new StringBuilder();
            text.AppendLine(DateTime.Now.ToString("O") + " " + source);
            text.AppendLine(exception?.ToString() ?? "(no exception object)");
            text.AppendLine();
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "chaoguang-crash.log"), text.ToString());
            AppLog.Exception(source, exception);
            ErrorReporter.Report(source, exception?.ToString() ?? "(no exception object)");
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            window = new MainWindow();
            CurrentWindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            window.Activate();
        }
        catch (Exception ex)
        {
            LogException("OnLaunched", ex);
            throw;
        }
    }
}