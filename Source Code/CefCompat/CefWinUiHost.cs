// 将 CefSharp 浏览器作为与 WinUI 3 主窗口关联的无边框顶层窗口嵌入页面区域。
// WinUI 3 的 XAML DirectComposition 表面会覆盖普通 Win32 子 HWND，因此使用拥有者关系 + 屏幕坐标同步的方式承载 CEF。
using Microsoft.UI.Xaml;
using Border = Microsoft.UI.Xaml.Controls.Border;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using WinRT.Interop;

namespace Chaoguang.Desktop;

public sealed partial class MainWindow
{
    private Form cefHostForm;
    private IntPtr cefParentHwnd;
    private Cef.CefWebView cefActiveView;
    private bool cefHostInitialized;
    private bool cefHostVisible;
    internal bool IntroOverlayVisible;
    private int cefLastX = -1, cefLastY = -1, cefLastW = -1, cefLastH = -1;

    private const int GWL_HWNDPARENT = -8;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern IntPtr SetWindowLong32(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out WinRect rect);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    private static IntPtr SetWindowLongPtrSafe(IntPtr hWnd, int nIndex, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : SetWindowLong32(hWnd, nIndex, value);

    private void EnsureCefHost()
    {
        if (cefHostInitialized) return;
        cefHostInitialized = true;
        try
        {
            cefParentHwnd = WindowNative.GetWindowHandle(this);
            ClampWindowToDisplay();
            cefHostForm = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                BackColor = System.Drawing.Color.White,
                ControlBox = false,
                Visible = false
            };
            cefHostForm.CreateControl();
            SetWindowLongPtrSafe(cefHostForm.Handle, GWL_HWNDPARENT, cefParentHwnd);
            RootGrid.LayoutUpdated += (_, _) => UpdateCefHostBounds();
            PageArea.LayoutUpdated += (_, _) => UpdateCefHostBounds();
            SizeChanged += (_, _) => UpdateCefHostBounds();
            Activated += (_, _) => UpdateCefHostBounds();
            var syncTimer = new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            syncTimer.Tick += (_, _) => UpdateCefHostBounds();
            syncTimer.Start();
            Closed += (_, _) => { try { cefHostForm?.Close(); cefHostForm?.Dispose(); } catch { } };
        }
        catch (Exception ex) { AppLog.Write("CEF-HOST", "初始化宿主失败：" + ex.Message); }
    }

    private void ClampWindowToDisplay()
    {
        try
        {
            var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(cefParentHwnd);
            var appWindow = Microsoft.UI.Windowing.AppWindow.GetFromWindowId(windowId);
            double scale = Math.Max(1.0, GetDpiForWindow(cefParentHwnd) / 96.0);
            int maxDipW = (int)Math.Floor(GetSystemMetrics(0) / scale) - 8;
            int maxDipH = (int)Math.Floor(GetSystemMetrics(1) / scale) - 8;
            var size = appWindow.Size;
            int w = Math.Max(480, Math.Min(size.Width, maxDipW));
            int h = Math.Max(320, Math.Min(size.Height, maxDipH));
            if (w != size.Width || h != size.Height)
                appWindow.Resize(new Windows.Graphics.SizeInt32(w, h));
            var pos = appWindow.Position;
            int x = Math.Max(0, Math.Min(pos.X, Math.Max(0, maxDipW - w)));
            int y = Math.Max(0, Math.Min(pos.Y, Math.Max(0, maxDipH - h)));
            if (x != pos.X || y != pos.Y)
                appWindow.Move(new Windows.Graphics.PointInt32(x, y));
        }
        catch (Exception ex) { AppLog.Write("CEF-HOST", "调整窗口尺寸失败：" + ex.Message); }
    }

    private void SetCefHostFormBounds(int x, int y, int w, int h, bool visible)
    {
        try
        {
            if (!visible)
            {
                if (cefHostVisible)
                {
                    cefHostForm.Hide();
                    cefHostVisible = false;
                }
                cefLastX = cefLastY = cefLastW = cefLastH = -1;
                return;
            }
            if (!cefHostVisible)
            {
                cefHostForm.Show();
                cefHostVisible = true;
                cefLastX = cefLastY = cefLastW = cefLastH = -1;
            }
            if (x == cefLastX && y == cefLastY && w == cefLastW && h == cefLastH) return;
            cefLastX = x; cefLastY = y; cefLastW = w; cefLastH = h;
            SetWindowPos(cefHostForm.Handle, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE);
        }
        catch (Exception ex) { AppLog.Write("CEF-HOST", "更新宿主位置失败：" + ex.Message); }
    }

    private void UpdateCefHostBounds()
    {
        if (cefHostForm == null || cefParentHwnd == IntPtr.Zero) return;
        try
        {
            // XAML Flyout / ContentDialog / 初次进入动画是全屏浮层，先隐藏浏览器窗口避免遮挡。
            if (IntroOverlayVisible)
            {
                SetCefHostFormBounds(0, 0, 1, 1, false);
                return;
            }
            var xamlRoot = PageArea?.XamlRoot;
            if (xamlRoot != null && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot).Count > 0)
            {
                SetCefHostFormBounds(0, 0, 1, 1, false);
                return;
            }
            // 地址栏建议层属于主窗口 XAML 表面，会被拥有者关系下的 CEF 顶层窗口遮住；
            // 建议展开时暂隐 CEF 宿主，保证建议可点击，关闭后立即恢复网页。
            if (SuggestLayer?.Visibility == Visibility.Visible)
            {
                SetCefHostFormBounds(0, 0, 1, 1, false);
                return;
            }

            var point = PageArea.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
            double dpi = Math.Max(96, GetDpiForWindow(cefParentHwnd)) / 96.0;
            GetWindowRect(cefParentHwnd, out var winRect);
            int x = winRect.Left + (int)Math.Round(point.X * dpi);
            int y = winRect.Top + (int)Math.Round(point.Y * dpi);
            // 下载侧边栏覆盖在 PageArea 右侧，收窄浏览器宿主。
            double availableWidth = PageArea.ActualWidth;
            if (downloadSidebarOpen && downloadSidebar != null)
                availableWidth = Math.Max(0, availableWidth - downloadSidebar.ActualWidth);
            int w = Math.Max(1, (int)Math.Round(availableWidth * dpi));
            int h = Math.Max(1, (int)Math.Round(PageArea.ActualHeight * dpi));
            SetCefHostFormBounds(x, y, w, h, true);
        }
        catch (Exception ex) { AppLog.Write("CEF-HOST", "计算宿主位置失败：" + ex.Message); }
    }

    internal Microsoft.UI.Xaml.XamlRoot PageXamlRoot => PageArea?.XamlRoot;
    internal void OpenNewTabFromCef(string url) => DispatcherQueue.TryEnqueue(() => CreateTab(url));
    internal bool IsAdBlockExceptionForCef(string host) => IsAdBlockException(host);
    internal void RunQrCode() => QrCode_Click(null, null);
    internal void RunScreenshot() => Screenshot_Click(null, null);

    private void ShowCefView(Cef.CefWebView view)
    {
        EnsureCefHost();
        if (cefHostForm == null) return;
        if (ReferenceEquals(cefActiveView, view) && (view == null || cefHostForm.Controls.Contains(view))) return;
        cefHostForm.Controls.Clear();
        cefActiveView = view;
        if (view != null)
        {
            view.Dock = DockStyle.Fill;
            cefHostForm.Controls.Add(view);
        }
        UpdateCefHostBounds();
    }

    // 扩展 popup 浮层：同样使用与主窗口关联的顶层承载窗口，锚定在 XAML 浮层中的网页占位区。
    private Form cefPopupForm;
    private IntPtr cefPopupHwnd;
    private Cef.CefWebView cefPopupView;
    private FrameworkElement cefPopupAnchor;
    private bool cefPopupInitialized;
    private bool cefPopupVisible;
    private Border cefPopupDim;
    private Border cefPopupCard;
    private FrameworkElement cefPopupContentArea;

    internal void ShowCefPopup(Cef.CefWebView view, FrameworkElement anchor, Border dim, Border card, FrameworkElement contentArea)
    {
        try
        {
            CloseCefPopup();
            cefPopupAnchor = anchor;
            cefPopupDim = dim;
            cefPopupCard = card;
            cefPopupContentArea = contentArea;
            cefPopupView = view;
            if (cefPopupDim != null) cefPopupDim.Visibility = Visibility.Visible;
            if (cefPopupCard != null) cefPopupCard.Visibility = Visibility.Visible;
            if (!cefPopupInitialized)
            {
                cefPopupInitialized = true;
                cefPopupHwnd = WindowNative.GetWindowHandle(this);
                cefPopupForm = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    BackColor = System.Drawing.Color.White,
                    ControlBox = false,
                    Visible = false
                };
                cefPopupForm.CreateControl();
                SetWindowLongPtrSafe(cefPopupForm.Handle, GWL_HWNDPARENT, cefPopupHwnd);
            }
            if (view != null)
            {
                view.Dock = DockStyle.Fill;
                cefPopupForm.Controls.Add(view);
            }
            UpdateCefPopupBounds();
            RootGrid.LayoutUpdated += CefPopup_LayoutUpdated;
        }
        catch (Exception ex) { AppLog.Write("CEF-POPUP", "显示扩展浮层失败：" + ex.Message); }
    }

    private void CefPopup_LayoutUpdated(object sender, object e) => UpdateCefPopupBounds();

    private void UpdateCefPopupBounds()
    {
        if (cefPopupForm == null || cefPopupContentArea == null || cefPopupHwnd == IntPtr.Zero) return;
        try
        {
            var point = cefPopupContentArea.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
            double dpi = Math.Max(96, GetDpiForWindow(cefPopupHwnd)) / 96.0;
            GetWindowRect(cefPopupHwnd, out var winRect);
            int x = winRect.Left + (int)Math.Round(point.X * dpi);
            int y = winRect.Top + (int)Math.Round(point.Y * dpi);
            int w = Math.Max(1, (int)Math.Round(cefPopupContentArea.ActualWidth * dpi));
            int h = Math.Max(1, (int)Math.Round(cefPopupContentArea.ActualHeight * dpi));
            if (!cefPopupVisible) { cefPopupForm.Show(); cefPopupVisible = true; }
            SetWindowPos(cefPopupForm.Handle, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE);
            UpdateCefHostBounds();
        }
        catch { }
    }

    internal void CloseCefPopup()
    {
        try
        {
            RootGrid.LayoutUpdated -= CefPopup_LayoutUpdated;
        }
        catch { }
        try { if (cefPopupForm != null) cefPopupForm.Controls.Clear(); } catch { }
        try { cefPopupView?.Close(); } catch { }
        cefPopupView = null;
        if (cefPopupForm != null && cefPopupVisible)
        {
            try { cefPopupForm.Hide(); } catch { }
            cefPopupVisible = false;
        }
        if (cefPopupDim != null) cefPopupDim.Visibility = Visibility.Collapsed;
        if (cefPopupCard != null) cefPopupCard.Visibility = Visibility.Collapsed;
        cefPopupAnchor = null;
        cefPopupContentArea = null;
        UpdateCefHostBounds();
    }
}
