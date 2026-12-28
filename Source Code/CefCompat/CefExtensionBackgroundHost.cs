// MV2 background page / scripts 与 MV3 service_worker 的隐藏 CEF 后台宿主。
using CefSharp;
using CefSharp.Handler;
using CefSharp.WinForms;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace Chaoguang.Desktop.Cef;

public sealed class CefExtensionBackgroundHost : IDisposable
{
    private readonly CefExtensionInfo extension;
    private Form form;
    private ChromiumWebBrowser browser;
    private bool disposed;

    internal CefExtensionBackgroundHost(CefExtensionInfo extension) => this.extension = extension;

    public void Start()
    {
        try
        {
            form = new HiddenBackgroundForm
            {
                ShowInTaskbar = false,
                FormBorderStyle = FormBorderStyle.None,
                Width = 1,
                Height = 1,
                Opacity = 0,
                StartPosition = FormStartPosition.Manual,
                Location = new System.Drawing.Point(-32000, -32000)
            };
            var handle = form.Handle;
            var context = MainWindow.Current?.ActiveCefView?.CoreWebView2?.Environment?.RequestContext ?? CefSharp.Cef.GetGlobalRequestContext();
            browser = new ChromiumWebBrowser(CefExtensionEngine.ToVirtualUrl(extension.Id, "__cg_background.html"), context)
            {
                Dock = DockStyle.Fill
            };
            form.Controls.Add(browser);
            // WinForms 中隐藏 Form 的子控件句柄不会创建，CEF 浏览器因此永不初始化；
            // 先短暂 Show 再 Hide 触发句柄创建与初始导航，窗口位于屏幕外且完全透明。
            form.Show();
            form.Hide();
            browser.JavascriptMessageReceived += (_, e) =>
            {
                try
                {
                    string json = e.Message?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(json)) CefExtensionRuntime.HandleJsMessage(json, browser, e.Frame);
                }
                catch (Exception ex) { AppLog.Write("CEF-EXT", "后台消息处理失败：" + ex.Message); }
            };
            browser.RequestHandler = new BackgroundRequestHandler();
            browser.LoadError += (_, e) =>
                AppLog.Write("CEF-EXT", "BG-LOAD-ERR " + extension.Id + " " + e.FailedUrl + " " + e.ErrorCode);
            browser.FrameLoadEnd += (_, e) =>
            {
                if (!e.Frame.IsMain || e.Url == null || !e.Url.StartsWith(CefExtensionEngine.VirtualOrigin + "/" + extension.Id + "/", StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    browser.GetBrowser().MainFrame.ExecuteJavaScriptAsync(
                        "window.__cgReceive && window.__cgReceive(" +
                        JsonSerializer.Serialize(JsonSerializer.Serialize(new { t = "install", extId = extension.Id })) + ");");
                }
                catch { }
            };
            CefExtensionRuntime.RegisterBrowser(browser);
        }
        catch (Exception ex)
        {
            AppLog.Write("CEF-EXT", "创建后台宿主失败：" + extension.Name + "：" + ex.Message);
            Dispose();
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { CefExtensionRuntime.UnregisterBrowser(browser); } catch { }
        try { browser?.Dispose(); } catch { }
        try { form?.Close(); form?.Dispose(); } catch { }
        browser = null;
        form = null;
    }

    // 后台页只为创建 Win32 句柄短暂 Show，不能抢走主窗口焦点或出现在任务切换中。
    private sealed class HiddenBackgroundForm : Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    private sealed class BackgroundRequestHandler : RequestHandler
    {
        protected override IResourceRequestHandler GetResourceRequestHandler(IWebBrowser chromiumWebBrowser, IBrowser browser,
            IFrame frame, IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
            => new BackgroundResourceRequestHandler();
    }

    private sealed class BackgroundResourceRequestHandler : ResourceRequestHandler
    {
        protected override IResourceHandler GetResourceHandler(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request)
        {
            string url = request?.Url ?? "";
            if (url.Contains("__cg_msg", StringComparison.OrdinalIgnoreCase))
                return CefExtensionRuntime.HandleBridgeRequest(url, request.PostData, chromiumWebBrowser, browser, frame);
            if (CefExtensionEngine.TryParseVirtualUrl(url, out var extId, out var relative))
                return CefExtensionEngine.CreateResourceHandler(frame, "chrome-extension://" + extId + "/" + relative);
            string initiator = frame?.Url ?? "";
            if (CefExtensionEngine.TryParseVirtualUrl(initiator, out var srcExt, out _))
            {
                // 虚拟源页面的浏览器自动 favicon 请求指向 http://127.0.0.1/favicon.ico，
                // 不应被当作扩展对外 fetch 转发到本机 80 端口。
                if (url.EndsWith("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                    return new ResourceHandler("image/x-icon", new MemoryStream(), autoDisposeStream: true)
                    { StatusCode = 404, StatusText = "Not Found", ResponseLength = 0 };
                return CefExtensionRuntime.HandleExtensionFetch(srcExt, request);
            }
            return null;
        }
    }
}
