// WinForms 承载的 CefSharp 浏览器控件，接口对齐原 WinUI WebView2 控件用法。
using CefSharp;
using CefSharp.WinForms;
using System.Windows.Forms;

namespace Chaoguang.Desktop.Cef;

public sealed class CefWebView : Control
{
    private ChromiumWebBrowser chromium;
    public CoreWebView2Environment Environment { get; private set; }
    public CoreWebView2 CoreWebView2 { get; private set; }
    public Microsoft.UI.Xaml.XamlRoot XamlRoot => MainWindow.Current?.PageXamlRoot;

    public Task EnsureCoreWebView2Async(CoreWebView2Environment envOverride = null)
    {
        Environment = envOverride ?? Environment;
        if (CoreWebView2 != null) return Task.CompletedTask;
        try
        {
            var context = Environment?.RequestContext ?? CefSharp.Cef.GetGlobalRequestContext();
            chromium = new ChromiumWebBrowser("about:blank", context)
            {
                Dock = DockStyle.Fill,
                BackColor = System.Drawing.Color.White,
                KeyboardHandler = new BrowserAcceleratorHandler()
            };
            Controls.Add(chromium);
            CoreWebView2 = new CoreWebView2(chromium, Environment);
        }
        catch (Exception ex) { AppLog.Write("CEF", "创建浏览器失败：" + ex.Message); }
        return Task.CompletedTask;
    }

    public void Close()
    {
        if (chromium != null) CefExtensionRuntime.UnregisterBrowser(chromium);
        try { Controls.Clear(); } catch { }
        try { chromium?.Dispose(); } catch { }
        chromium = null;
        CoreWebView2 = null;
    }

    // 网页 HWND 拥有键盘焦点时 WinUI 的 KeyDown 不会触发；在 CEF 收到按键前转发浏览器级快捷键。
    private sealed class BrowserAcceleratorHandler : IKeyboardHandler
    {
        public bool OnPreKeyEvent(IWebBrowser chromiumWebBrowser, IBrowser browser, KeyType type, int key,
            int nativeKeyCode, CefEventFlags modifiers, bool isSystemKey, ref bool isKeyboardShortcut)
        {
            if (type != KeyType.KeyDown && type != KeyType.RawKeyDown) return false;
            bool ctrl = modifiers.HasFlag(CefEventFlags.ControlDown);
            bool shift = modifiers.HasFlag(CefEventFlags.ShiftDown);
            bool alt = modifiers.HasFlag(CefEventFlags.AltDown);
            if (!ctrl && !alt) return false;
            var main = MainWindow.Current;
            return main != null && main.TryInvokeBrowserAccelerator(key, ctrl, shift, alt);
        }

        public bool OnKeyEvent(IWebBrowser chromiumWebBrowser, IBrowser browser, KeyType type, int key,
            int nativeKeyCode, CefEventFlags modifiers, bool isSystemKey) => false;
    }
}
