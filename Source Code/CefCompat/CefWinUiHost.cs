// 将 CefSharp 浏览器作为与 WinUI 3 主窗口关联的无边框顶层窗口嵌入页面区域。
// WinUI 3 的 XAML DirectComposition 表面会覆盖普通 Win32 子 HWND，因此使用拥有者关系 + 屏幕坐标同步的方式承载 CEF。
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Border = Microsoft.UI.Xaml.Controls.Border;
using System.Runtime.InteropServices;
using System.Text;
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
    // 模态对话框（设置、扩展管理等 ContentDialog）渲染在主 WinUI 窗口表面，
    // 位于 cefHostForm 之下而被遮挡；对话框打开期间用网页快照垫底，保证设置完整可见且网页不消失。
    private Microsoft.UI.Xaml.Controls.Image cefPageSnapshot;
    private DateTime lastSnapshotUtc = DateTime.MinValue;
    private const int SnapshotIntervalMs = 2500;

    private const int GWL_HWNDPARENT = -8;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOOWNERZORDER = 0x0200;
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
    private static extern bool ClientToScreen(IntPtr hWnd, ref WinPoint lpPoint);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentProcessId();

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WinPoint { public int X; public int Y; }

    private static IntPtr SetWindowLongPtrSafe(IntPtr hWnd, int nIndex, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : SetWindowLong32(hWnd, nIndex, value);

    private void EnsureCefHost()
    {
        if (cefHostInitialized) return;
        cefHostInitialized = true;
        try
        {
            cefParentHwnd = WindowNative.GetWindowHandle(this);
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
            EnsurePageSnapshot();
            Closed += (_, _) => { try { cefHostForm?.Close(); cefHostForm?.Dispose(); } catch { } };
        }
        catch (Exception ex) { AppLog.Write("CEF-HOST", "初始化宿主失败：" + ex.Message); }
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

    private void EnsurePageSnapshot()
    {
        if (cefPageSnapshot != null) return;
        cefPageSnapshot = new Microsoft.UI.Xaml.Controls.Image
        {
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        Microsoft.UI.Xaml.Controls.Grid.SetRow(cefPageSnapshot, 3);
        int index = RootGrid.Children.IndexOf(PageArea);
        if (index >= 0) RootGrid.Children.Insert(index + 1, cefPageSnapshot);
        else RootGrid.Children.Add(cefPageSnapshot);
    }

    // MenuFlyout / ToolTip 由 WinUI 放到独立 PopupWindowSiteBridge 顶层窗口，可由 Z 序提升；
    // ContentDialog / 自定义 Flyout 则在主窗口表面绘制，需要网页快照垫底才不会被 CEF 宿主遮挡。
    private static bool IsIndependentPopupVisual(DependencyObject root, int depth = 0)
    {
        if (root == null || depth > 12) return false;
        string typeName = root.GetType().Name;
        if (typeName.IndexOf("MenuFlyout", StringComparison.OrdinalIgnoreCase) >= 0 ||
            typeName.IndexOf("ToolTip", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
            if (IsIndependentPopupVisual(VisualTreeHelper.GetChild(root, i), depth + 1)) return true;
        return false;
    }

    private void CapturePageSnapshot()
    {
        try
        {
            if (cefPageSnapshot == null || !cefHostVisible) return;
            GetWindowRect(cefHostForm.Handle, out var r);
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w <= 4 || h <= 4) return;
            // 仅在主窗口处于前台时更新快照，避免把遮挡在浏览器之上的其它窗口（深色 IDE 等）拍进去形成黑条。
            bool foreground = GetForegroundWindow() == cefParentHwnd ||
                GetWindowThreadProcessId(GetForegroundWindow(), out var fgPid) == GetCurrentProcessId();
            if (!foreground) { lastSnapshotUtc = DateTime.UtcNow; return; }
            using var bmp = new System.Drawing.Bitmap(w, h);
            using var g = System.Drawing.Graphics.FromImage(bmp);
            IntPtr hdc = g.GetHdc();
            bool printed = PrintWindow(cefHostForm.Handle, hdc, 2);
            g.ReleaseHdc(hdc);
            bool usable = false;
            if (printed)
            {
                for (int sx = 1; sx <= 5 && !usable; sx++)
                    for (int sy = 1; sy <= 5 && !usable; sy++)
                    {
                        var c = bmp.GetPixel(w * sx / 6, h * sy / 6);
                        if (c.R + c.G + c.B > 24) usable = true;
                    }
            }
            if (!usable) g.CopyFromScreen(r.Left, r.Top, 0, 0, new System.Drawing.Size(w, h));
            string path = Path.Combine(Path.GetTempPath(), "cg-page-snapshot.png");
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
            var img = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage
            {
                CreateOptions = Microsoft.UI.Xaml.Media.Imaging.BitmapCreateOptions.IgnoreImageCache,
                UriSource = new Uri(path, UriKind.Absolute)
            };
            cefPageSnapshot.Source = img;
            lastSnapshotUtc = DateTime.UtcNow;
        }
        catch (Exception ex) { AppLog.Write("CEF-HOST", "捕获网页快照失败：" + ex.Message); }
    }

    // 将 WinUI 的 XAML 弹层窗口（MenuFlyout / ContentDialog / Flyout / ToolTip）提升到 CEF 宿主之上，
    // 并返回最上层的弹层窗口句柄，供扩展 popup 网页继续叠在弹层卡片内容区之上。
    // 之前采用「有弹层就隐藏 CEF 宿主窗口」的做法，会导致打开设置、更多菜单或部分扩展时网页消失、关闭又出现；
    // Edge 的实现是网页始终可见，弹层只是覆盖在网页之上，因此这里改为只调整 Z 序。
    private IntPtr RaiseXamlPopupsAboveCefHost(IntPtr insertAfter)
    {
        uint pid = GetCurrentProcessId();
        var popups = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint wpid);
            if (wpid != pid) return true;
            var sb = new StringBuilder(256);
            GetClassName(hWnd, sb, sb.Capacity);
            if (sb.ToString().IndexOf("Popup", StringComparison.OrdinalIgnoreCase) >= 0)
                popups.Add(hWnd);
            return true;
        }, IntPtr.Zero);
        // SetWindowPos 的 hWndInsertAfter 表示“放到该窗口之后（下方）”，所以要把弹层提升到其他窗口
        // 之上必须传 HWND_TOP（IntPtr.Zero）。EnumWindows 已是自顶向下顺序，逆序逐个置顶可保持
        // 弹层之间的相对层次，同时全部位于 CEF 宿主之上。
        for (int i = popups.Count - 1; i >= 0; i--)
            SetWindowPos(popups[i], IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        return popups.Count > 0 ? popups[0] : insertAfter;
    }

    private void UpdateCefHostBounds()
    {
        if (cefHostForm == null || cefParentHwnd == IntPtr.Zero) return;
        try
        {
            // 仅初次进入动画期间不显示网页。
            if (IntroOverlayVisible)
            {
                SetCefHostFormBounds(0, 0, 1, 1, false);
                if (cefPageSnapshot != null) cefPageSnapshot.Visibility = Visibility.Collapsed;
                return;
            }
            var xamlRoot = PageArea?.XamlRoot;
            var popups = xamlRoot != null
                ? Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)
                : null;
            int popupCount = popups?.Count ?? 0;
            bool hasInWindowPopup = false;
            if (popups != null)
            {
                foreach (var popup in popups)
                    if (!IsIndependentPopupVisual(popup.Child)) { hasInWindowPopup = true; break; }
            }
            // 地址栏建议层与模态对话框绘制在主窗口 XAML 表面，会被 CEF 顶层窗口遮住；
            // 显示这些浮层时用网页快照垫底并暂隐 CEF 宿主，保证浮层完整可见且网页不消失，关闭后立即恢复实时网页。
            if (hasInWindowPopup || SuggestLayer?.Visibility == Visibility.Visible)
            {
                EnsurePageSnapshot();
                if (cefPageSnapshot != null)
                {
                    if ((DateTime.UtcNow - lastSnapshotUtc).TotalMilliseconds > SnapshotIntervalMs)
                        CapturePageSnapshot();
                    cefPageSnapshot.Visibility = Visibility.Visible;
                }
                SetCefHostFormBounds(0, 0, 1, 1, false);
                return;
            }
            if (cefPageSnapshot != null) cefPageSnapshot.Visibility = Visibility.Collapsed;

            var point = PageArea.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
            double dpi = Math.Max(96, GetDpiForWindow(cefParentHwnd)) / 96.0;
            // 用客户区原点而非 GetWindowRect：WinUI 窗口带不可见 resize 边框（最大化时约 12px），
            // 直接用窗口矩形会把 CEF 宿主向左/上偏移并超出窗口框体，导致上方面板与网页错位。
            var clientOrigin = new WinPoint { X = 0, Y = 0 };
            ClientToScreen(cefParentHwnd, ref clientOrigin);
            int x = clientOrigin.X + (int)Math.Round(point.X * dpi);
            int y = clientOrigin.Y + (int)Math.Round(point.Y * dpi);
            // 下载侧边栏覆盖在 PageArea 右侧，收窄浏览器宿主。
            double availableWidth = PageArea.ActualWidth;
            if (downloadSidebarOpen && downloadSidebar != null)
                availableWidth = Math.Max(0, availableWidth - downloadSidebar.ActualWidth);
            int w = Math.Max(1, (int)Math.Round(availableWidth * dpi));
            int h = Math.Max(1, (int)Math.Round(PageArea.ActualHeight * dpi));
            SetCefHostFormBounds(x, y, w, h, true);
            if ((DateTime.UtcNow - lastSnapshotUtc).TotalMilliseconds > SnapshotIntervalMs)
                CapturePageSnapshot();

            // XAML 弹层先叠到主网页宿主之上，扩展 popup 网页再叠到弹层卡片内容区之上；网页本身始终可见。
            IntPtr topOverlay = popupCount > 0
                ? RaiseXamlPopupsAboveCefHost(cefHostForm.Handle)
                : cefHostForm.Handle;
            if (cefPopupForm != null && cefPopupVisible)
            {
                SetWindowPos(cefPopupForm.Handle, topOverlay, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }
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

    // 扩展 popup 浮层：独立顶层承载窗口（自带标题栏与关闭按钮），锚定在工具栏图标下方。
    // 不使用 XAML 大卡片/全屏暗层，网页始终可见；点击外部或按 Esc 关闭。
    private Form cefPopupForm;
    private IntPtr cefPopupHwnd;
    private Cef.CefWebView cefPopupView;
    private FrameworkElement cefPopupAnchor;
    private bool cefPopupInitialized;
    private bool cefPopupVisible;
    private Panel cefPopupChrome;
    private Label cefPopupTitle;

    // Edge 风格：点击扩展弹层外部或按 Esc 关闭浮层。
    // 低层鼠标/键盘钩子可覆盖 CEF 网页区域（独立 HWND）中的点击，避免弹层“粘住”。
    private const int WH_MOUSE_LL = 14;
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_KEYDOWN = 0x0100;
    private const int VK_ESCAPE = 0x1B;
    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out WinPoint point);
    [StructLayout(LayoutKind.Sequential)]
    private struct LowLevelMouseInfo { public WinPoint Pt; public UIntPtr MouseData; public uint Flags; public uint Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LowLevelKeyInfo { public int VkCode; public int ScanCode; public uint Flags; public uint Time; public UIntPtr ExtraInfo; }
    private LowLevelHookProc popupMouseHook;
    private LowLevelHookProc popupKeyHook;
    private IntPtr popupMouseHookId = IntPtr.Zero;
    private IntPtr popupKeyHookId = IntPtr.Zero;

    private void InstallPopupDismissHooks()
    {
        if (popupMouseHookId != IntPtr.Zero) return;
        popupMouseHook = (nCode, wParam, lParam) =>
        {
            if (nCode >= 0 && wParam == (IntPtr)WM_LBUTTONDOWN && cefPopupVisible)
            {
                var info = Marshal.PtrToStructure<LowLevelMouseInfo>(lParam);
                if (!IsPointOnPopupOrAnchor(info.Pt))
                    DispatcherQueue.TryEnqueue(CloseCefPopup);
            }
            return CallNextHookEx(popupMouseHookId, nCode, wParam, lParam);
        };
        popupKeyHook = (nCode, wParam, lParam) =>
        {
            if (nCode >= 0 && wParam == (IntPtr)WM_KEYDOWN && cefPopupVisible)
            {
                var info = Marshal.PtrToStructure<LowLevelKeyInfo>(lParam);
                if (info.VkCode == VK_ESCAPE)
                    DispatcherQueue.TryEnqueue(CloseCefPopup);
            }
            return CallNextHookEx(popupKeyHookId, nCode, wParam, lParam);
        };
        IntPtr module = GetModuleHandle(null);
        popupMouseHookId = SetWindowsHookEx(WH_MOUSE_LL, popupMouseHook, module, 0);
        popupKeyHookId = SetWindowsHookEx(WH_KEYBOARD_LL, popupKeyHook, module, 0);
    }

    private void RemovePopupDismissHooks()
    {
        if (popupMouseHookId != IntPtr.Zero) { UnhookWindowsHookEx(popupMouseHookId); popupMouseHookId = IntPtr.Zero; }
        if (popupKeyHookId != IntPtr.Zero) { UnhookWindowsHookEx(popupKeyHookId); popupKeyHookId = IntPtr.Zero; }
        popupMouseHook = null;
        popupKeyHook = null;
    }

    private bool IsPointOnPopupOrAnchor(WinPoint point)
    {
        try
        {
            if (cefPopupForm != null && cefPopupVisible)
            {
                GetWindowRect(cefPopupForm.Handle, out var r);
                if (point.X >= r.Left && point.X <= r.Right && point.Y >= r.Top && point.Y <= r.Bottom) return true;
            }
            if (cefPopupAnchor != null && RootGrid != null)
            {
                var pt = cefPopupAnchor.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
                double dpi = Math.Max(96, GetDpiForWindow(cefPopupHwnd)) / 96.0;
                GetWindowRect(cefPopupHwnd, out var win);
                int left = win.Left + (int)Math.Round(pt.X * dpi);
                int top = win.Top + (int)Math.Round(pt.Y * dpi);
                int right = left + (int)Math.Round(Math.Max(1, cefPopupAnchor.ActualWidth) * dpi);
                int bottom = top + (int)Math.Round(Math.Max(1, cefPopupAnchor.ActualHeight) * dpi);
                if (point.X >= left - 4 && point.X <= right + 4 && point.Y >= top - 4 && point.Y <= bottom + 4) return true;
            }
        }
        catch { }
        return false;
    }

    internal void ShowCefPopup(Cef.CefWebView view, FrameworkElement anchor, string title)
    {
        try
        {
            CloseCefPopup();
            cefPopupAnchor = anchor;
            cefPopupView = view;
            if (!cefPopupInitialized)
            {
                cefPopupInitialized = true;
                cefPopupHwnd = WindowNative.GetWindowHandle(this);
                cefPopupForm = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    BackColor = System.Drawing.Color.FromArgb(255, 210, 216, 226),
                    Padding = new Padding(1),
                    ControlBox = false,
                    Visible = false
                };
                cefPopupForm.CreateControl();
                SetWindowLongPtrSafe(cefPopupForm.Handle, GWL_HWNDPARENT, cefPopupHwnd);
            }
            cefPopupTitle = new Label
            {
                Dock = DockStyle.Left,
                Width = 300,
                AutoSize = false,
                Padding = new Padding(8, 0, 0, 0),
                TextAlign = System.Drawing.ContentAlignment.MiddleLeft,
                ForeColor = System.Drawing.Color.FromArgb(255, 32, 36, 44),
                Font = new System.Drawing.Font("Segoe UI", 9F, System.Drawing.FontStyle.Bold)
            };
            var close = new Button
            {
                Dock = DockStyle.Right,
                Width = 36,
                Text = "\u00D7",
                FlatStyle = FlatStyle.Flat,
                BackColor = System.Drawing.Color.White,
                ForeColor = System.Drawing.Color.FromArgb(255, 60, 64, 72),
                Font = new System.Drawing.Font("Segoe UI", 12F, System.Drawing.FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            close.FlatAppearance.BorderSize = 0;
            close.Click += (_, _) => CloseCefPopup();
            cefPopupChrome = new Panel { Dock = DockStyle.Top, Height = 36, BackColor = System.Drawing.Color.White };
            cefPopupChrome.Controls.Add(close);
            cefPopupChrome.Controls.Add(cefPopupTitle);
            if (view != null)
            {
                view.Dock = DockStyle.Fill;
                cefPopupForm.Controls.Add(view);
            }
            cefPopupForm.Controls.Add(cefPopupChrome);
            cefPopupTitle.Text = title ?? "扩展";
            UpdateCefPopupBounds();
            InstallPopupDismissHooks();
            RootGrid.LayoutUpdated += CefPopup_LayoutUpdated;
        }
        catch (Exception ex) { AppLog.Write("CEF-POPUP", "显示扩展浮层失败：" + ex.Message); }
    }

    private void CefPopup_LayoutUpdated(object sender, object e) => UpdateCefPopupBounds();

    private void UpdateCefPopupBounds()
    {
        if (cefPopupForm == null || cefPopupAnchor == null || cefPopupHwnd == IntPtr.Zero) return;
        try
        {
            var point = cefPopupAnchor.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
            double dpi = Math.Max(96, GetDpiForWindow(cefPopupHwnd)) / 96.0;
            GetWindowRect(cefPopupHwnd, out var winRect);
            const double cardW = 360, cardH = 440;
            double left = Math.Max(4, Math.Min(point.X + cefPopupAnchor.ActualWidth - cardW, RootGrid.ActualWidth - cardW - 4));
            double top = Math.Max(4, Math.Min(point.Y + cefPopupAnchor.ActualHeight + 4, RootGrid.ActualHeight - cardH - 4));
            int x = winRect.Left + (int)Math.Round(left * dpi);
            int y = winRect.Top + (int)Math.Round(top * dpi);
            int w = Math.Max(1, (int)Math.Round(cardW * dpi));
            int h = Math.Max(1, (int)Math.Round(cardH * dpi));
            if (!cefPopupVisible) { cefPopupForm.Show(); cefPopupVisible = true; }
            SetWindowPos(cefPopupForm.Handle, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE);
            UpdateCefHostBounds();
        }
        catch { }
    }

    internal bool IsCefPopupOpenFor(FrameworkElement anchor) => cefPopupVisible && ReferenceEquals(cefPopupAnchor, anchor);

    internal void CloseCefPopup()
    {
        try
        {
            RootGrid.LayoutUpdated -= CefPopup_LayoutUpdated;
        }
        catch { }
        RemovePopupDismissHooks();
        try { if (cefPopupForm != null) cefPopupForm.Controls.Clear(); } catch { }
        try { cefPopupView?.Close(); } catch { }
        cefPopupView = null;
        if (cefPopupForm != null && cefPopupVisible)
        {
            try { cefPopupForm.Hide(); } catch { }
            cefPopupVisible = false;
        }
        cefPopupAnchor = null;
        cefPopupTitle = null;
        cefPopupChrome = null;
        UpdateCefHostBounds();
    }
}
