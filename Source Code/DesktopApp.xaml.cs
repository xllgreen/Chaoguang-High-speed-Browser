using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using System.Text;

namespace Chaoguang.Desktop;

public partial class App : Application
{
    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left; public int Top; public int Right; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length;
        public int Flags;
        public int ShowCmd;
        public WinPoint PtMinPosition;
        public WinPoint PtMaxPosition;
        public WinRect RcNormalPosition;
    }

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(IntPtr hWnd, ref WindowPlacement lpwndpl);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(IntPtr hWnd, ref WindowPlacement lpwndpl);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private const string SingleInstanceName = @"Local\ChaoguangHighSpeedBrowser_SingleInstance";
    private static Mutex singleInstanceMutex;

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

    private void CenterWindow()
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(CurrentWindowHandle);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            var display = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(windowId, Microsoft.UI.Windowing.DisplayAreaFallback.Primary);
            var work = display.WorkArea;
            int width = Math.Min(1280, Math.Max(800, work.Width - 40));
            int height = Math.Min(820, Math.Max(560, work.Height - 40));
            // XAML MinWidth/MinHeight 使用 DIP，而 AppWindow/DisplayArea 使用物理像素；
            // 不要在此写入物理像素数值，否则高 DPI 下内容网格会被撑大到超出窗口，
            // 导致 CEF 宿主窗口越界、网页内容被裁切或显示为空白。
            appWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
            int left = work.X + Math.Max(0, (work.Width - width) / 2);
            int top = work.Y + Math.Max(0, (work.Height - height) / 2);
            appWindow.Move(new Windows.Graphics.PointInt32(left, top));
            // 同步 Win32 正常位置：若首次 Activate 时窗口处于最小化，AppWindow.Move 只写入最小化位置，
            // 用户或测试执行 SW_RESTORE 时会跳回系统默认的左上角位置而不是居中位置。
            try
            {
                var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
                if (GetWindowPlacement(CurrentWindowHandle, ref placement))
                {
                    placement.RcNormalPosition = new WinRect
                    {
                        Left = left, Top = top, Right = left + width, Bottom = top + height
                    };
                    SetWindowPlacement(CurrentWindowHandle, ref placement);
                }
            }
            catch { }
            AppLog.Write("WINDOW", "work=" + work.X + "," + work.Y + "," + work.Width + "x" + work.Height +
                " target=" + left + "," + top + "," + width + "x" + height +
                " actual=" + appWindow.Position.X + "," + appWindow.Position.Y + "," +
                appWindow.Size.Width + "x" + appWindow.Size.Height);
        }
        catch { }
    }

    private async Task CenterWindowLaterAsync()
    {
        try
        {
            await Task.Delay(250);
            CenterWindow();
        }
        catch { }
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

    /// <summary>防止两个进程共用同一个 CEF 个人资料目录（Chromium 会弹出“发生个人资料错误”）。已运行时激活其窗口并退出本实例。</summary>
    private bool EnsureSingleInstance()
    {
        try
        {
            singleInstanceMutex = new Mutex(true, SingleInstanceName, out bool createdNew);
            if (!createdNew)
            {
                int currentPid = Environment.ProcessId;
                EnumWindows((hWnd, _) =>
                {
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == currentPid) return true;
                    var sb = new StringBuilder(128);
                    GetClassName(hWnd, sb, sb.Capacity);
                    if (sb.ToString() == "WinUIDesktopWin32WindowClass")
                    {
                        ShowWindow(hWnd, 9);
                        SetForegroundWindow(hWnd);
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
                return false;
            }
            CleanStaleProfileLocks();
        }
        catch { }
        return true;
    }

    /// <summary>正常退出后清理可能残留的 Chromium Singleton 锁文件，避免下次启动误判个人资料被占用。</summary>
    private static void CleanStaleProfileLocks()
    {
        try
        {
            string profileRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
            foreach (var dir in new[] { profileRoot, Path.Combine(profileRoot, "Default") })
            {
                foreach (var name in new[] { "SingletonLock", "SingletonCookie", "SingletonSocket" })
                {
                    string path = Path.Combine(dir, name);
                    if (File.Exists(path)) File.Delete(path);
                }
            }
        }
        catch { }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            if (!EnsureSingleInstance())
            {
                Exit();
                return;
            }
            window = new MainWindow();
            CurrentWindowHandle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            // 先居中再激活，避免窗口以默认尺寸/位置先亮一帧再跳动。
            CenterWindow();
            window.Activate();
            // WinUI 首次布局完成后再校准一次，避免默认尺寸/位置覆盖居中设置。
            window.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                CenterWindow();
                _ = CenterWindowLaterAsync();
            });
        }
        catch (Exception ex)
        {
            LogException("OnLaunched", ex);
            throw;
        }
    }
}