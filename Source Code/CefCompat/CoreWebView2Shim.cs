// CoreWebView2 兼容外观：将现有浏览器功能代码映射到 CefSharp / Chromium Embedded Framework。
using CefSharp;
using CefSharp.Handler;
using CefSharp.WinForms;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage.Streams;

namespace Chaoguang.Desktop.Cef;

public sealed class CoreWebView2
{
    private readonly ChromiumWebBrowser browser;
    private readonly CoreWebView2Environment environment;
    private readonly Dictionary<string, string> documentScripts = new();
    private readonly CoreWebView2CookieManager cookieManager;
    private readonly CoreWebView2Profile profile;
    private string title = "";
    private volatile string currentUrl = "about:blank";
    private bool muted;
    private bool containsFullScreenElement;
    private readonly object navSync = new();
    private string queuedInitialUrl;
    private bool initialLoadSettled;
    private System.Threading.Timer initialLoadFallback;
    private bool navigationFailed;
    private static bool Trace => System.Environment.GetEnvironmentVariable("CHAOGUANG_TRACE") == "1";

    public CoreWebView2Settings Settings { get; } = new();
    public CoreWebView2Environment Environment => environment;
    public CoreWebView2CookieManager CookieManager => cookieManager;
    public CoreWebView2Profile Profile => profile;
    public string Source => currentUrl;
    public string DocumentTitle => title;
    public bool CanGoBack => browser.CanGoBack;
    public bool CanGoForward => browser.CanGoForward;
    public bool ContainsFullScreenElement => containsFullScreenElement;
    public bool IsMuted
    {
        get => muted;
        set
        {
            muted = value;
            try
            {
                browser.ExecuteScriptAsync("(function(){var m=" + (value ? "true" : "false") + ";" +
                    "window.__cgMuteObserver&&window.__cgMuteObserver.disconnect();" +
                    "function apply(){document.querySelectorAll('video,audio').forEach(function(e){try{e.muted=m;if(m)e.volume=0;}catch(_){}});}" +
                    "apply();if(m&&window.MutationObserver){window.__cgMuteObserver=new MutationObserver(apply);" +
                    "window.__cgMuteObserver.observe(document.documentElement||document,{childList:true,subtree:true});}})()");
            }
            catch { }
        }
    }

    public event EventHandler<object> SourceChanged;
    public event EventHandler<object> DocumentTitleChanged;
    public event TypedEventHandler<CoreWebView2, CoreWebView2NavigationStartingEventArgs> NavigationStarting;
    public event TypedEventHandler<CoreWebView2, CoreWebView2NavigationCompletedEventArgs> NavigationCompleted;
    public event TypedEventHandler<CoreWebView2, CoreWebView2NewWindowRequestedEventArgs> NewWindowRequested;
    public event TypedEventHandler<CoreWebView2, CoreWebView2PermissionRequestedEventArgs> PermissionRequested;
    public event TypedEventHandler<CoreWebView2, CoreWebView2DownloadStartingEventArgs> DownloadStarting;
    public event TypedEventHandler<CoreWebView2, CoreWebView2ContextMenuRequestedEventArgs> ContextMenuRequested;
    public event TypedEventHandler<CoreWebView2, CoreWebView2WebMessageReceivedEventArgs> WebMessageReceived;
    public event TypedEventHandler<CoreWebView2, CoreWebView2ServerCertificateErrorDetectedEventArgs> ServerCertificateErrorDetected;
    public event EventHandler<object> ContainsFullScreenElementChanged;
    public event TypedEventHandler<CoreWebView2, CoreWebView2WebResourceRequestedEventArgs> WebResourceRequested;
    private readonly List<(string Uri, CoreWebView2WebResourceContext Context)> webResourceFilters = new();

    internal CoreWebView2(ChromiumWebBrowser browser, CoreWebView2Environment environment)
    {
        this.browser = browser;
        this.environment = environment;
        cookieManager = new CoreWebView2CookieManager(() => environment?.RequestContext ?? CefSharp.Cef.GetGlobalRequestContext());
        profile = new CoreWebView2Profile(cookieManager);
        browser.AddressChanged += (_, e) =>
        {
            currentUrl = UnmapVirtualUrl(e.Address) ?? e.Address ?? currentUrl;
            Dispatch(() => SourceChanged?.Invoke(this, null));
        };
        browser.TitleChanged += (_, e) =>
        {
            title = e.Title ?? "";
            Dispatch(() => DocumentTitleChanged?.Invoke(this, null));
        };
        browser.LoadingStateChanged += (_, e) =>
        {
            // CEF 创建控件时会先异步加载 about:blank；在其完成前调用 browser.Load 会被静默丢弃，
            // 因此首个目标导航排队等待 LoadingStateChanged(false) 后一次性执行，避免盲重试。
            if (e.IsLoading) return;
            string queued;
            lock (navSync)
            {
                initialLoadSettled = true;
                queued = queuedInitialUrl;
                queuedInitialUrl = null;
                initialLoadFallback?.Dispose();
                initialLoadFallback = null;
            }
            if (!string.IsNullOrEmpty(queued)) DoLoad(queued);
        };
        browser.LoadError += (_, e) =>
        {
            // ERR_ABORTED 是前一次导航被新导航取代时的正常信号（典型：about:blank -> 首页），
            // 不是加载失败，不能向上报告否则首页会短暂显示“页面加载失败”。
            if (e.ErrorCode == CefErrorCode.Aborted)
            {
                AppLog.Write("CEF-NAV", "忽略被取代的导航 ERR_ABORTED " + (e.Frame?.Url ?? ""));
                return;
            }
            AppLog.Write("CEF-ERR", "LoadError " + e.ErrorCode + " " + e.ErrorText + " url=" + (e.Frame?.Url ?? ""));
            if (e.Frame != null && !e.Frame.IsMain) return;
            navigationFailed = true;
            Dispatch(() => NavigationCompleted?.Invoke(this, new CoreWebView2NavigationCompletedEventArgs
            {
                IsSuccess = false,
                WebErrorStatus = e.ErrorText ?? e.ErrorCode.ToString()
            }));
        };
        browser.FrameLoadEnd += (_, e) =>
        {
            if (!e.Frame.IsMain) return;
            if (navigationFailed) { navigationFailed = false; return; }
            int status = e.HttpStatusCode;
            bool ok = status == 0 || (status >= 200 && status < 400);
            Dispatch(() => NavigationCompleted?.Invoke(this, new CoreWebView2NavigationCompletedEventArgs
            {
                IsSuccess = ok,
                HttpStatusCode = status,
                WebErrorStatus = ok ? "" : "HTTP " + status
            }));
        };
        browser.FrameLoadStart += (_, e) =>
        {
            if (e.Frame.IsMain)
            {
                currentUrl = e.Frame.Url ?? currentUrl;
                Dispatch(() =>
                {
                    var args = new CoreWebView2NavigationStartingEventArgs { Uri = currentUrl, IsUserInitiated = true };
                    NavigationStarting?.Invoke(this, args);
                    if (args.Cancel) e.Frame.LoadUrl("about:blank");
                });
            }
        };
        browser.JavascriptMessageReceived += (_, e) =>
        {
            string json = e.Message?.ToString() ?? "";
            if (json.Contains("\"extId\"") && json.Contains("\"t\":\"ext-"))
            {
                CefExtensionRuntime.HandleJsMessage(json, browser, browser.GetBrowser()?.MainFrame);
                return;
            }
            Dispatch(() => WebMessageReceived?.Invoke(this, new CoreWebView2WebMessageReceivedEventArgs
            {
                Source = e.Frame?.Url ?? currentUrl,
                WebMessageAsJson = json,
                WebMessageAsString = System.Text.Json.JsonSerializer.Deserialize<string>(json) ?? json
            }));
        };
        CefExtensionRuntime.RegisterBrowser(browser);

        browser.RequestHandler = new CefRequestHandler(this);
        browser.DisplayHandler = new CefDisplayHandler(this);
        browser.DownloadHandler = new CefDownloadHandler(this);
        browser.LifeSpanHandler = new CefLifeSpanHandler(this);
        browser.PermissionHandler = new CefPermissionHandler(this);
        browser.MenuHandler = new CefWebMenuHandler(this);
        browser.RenderProcessMessageHandler = new CefRenderMessageHandler(this);
        // 注入 window.chrome.webview.postMessage 兼容桥，供密码自动填充与手势脚本使用。
        _ = AddScriptToExecuteOnDocumentCreatedAsync(
            "(function(){try{window.chrome=window.chrome||{};window.chrome.webview=window.chrome.webview||{postMessage:function(m){window.CefSharp.PostMessage(typeof m==='string'?m:JSON.stringify(m));}};}catch(e){}})();");
    }

    private static void Dispatch(Action action)
    {
        var dispatcher = MainWindow.Current?.DispatcherQueue;
        if (dispatcher != null) dispatcher.TryEnqueue(() => { try { action(); } catch { } });
        else { try { action(); } catch { } }
    }

    internal IReadOnlyDictionary<string, string> DocumentScripts
    {
        get { lock (documentScripts) return new Dictionary<string, string>(documentScripts); }
    }

    private void DoLoad(string target)
    {
        try
        {
            if (!browser.IsBrowserInitialized || !browser.IsHandleCreated) return;
            AppLog.Write("CEF-NAV", "执行导航 " + target + " address=" + (browser.Address ?? ""));
            browser.Load(target);
        }
        catch (Exception ex) { AppLog.Write("CEF-NAV", "导航失败 " + target + " " + ex.Message); }
    }

    private void FlushQueuedInitialNavigation()
    {
        string queued;
        lock (navSync)
        {
            queued = queuedInitialUrl;
            queuedInitialUrl = null;
            initialLoadSettled = true;
        }
        if (!string.IsNullOrEmpty(queued)) DoLoad(queued);
    }

    public void Navigate(string url)
    {
        string target = MapVirtualUrl(url);
        if (string.IsNullOrWhiteSpace(target)) target = "about:blank";
        currentUrl = UnmapVirtualUrl(target) ?? url;
        AppLog.Write("CEF-NAV", "Navigate " + target + " initialized=" + browser.IsBrowserInitialized + " handle=" + browser.IsHandleCreated);
        lock (navSync)
        {
            if (!initialLoadSettled)
            {
                queuedInitialUrl = target;
                if (initialLoadFallback == null)
                    initialLoadFallback = new System.Threading.Timer(_ => FlushQueuedInitialNavigation(), null, 5000, Timeout.Infinite);
                return;
            }
        }
        DoLoad(target);
    }

    public void LoadUrl(string url) => Navigate(url);
    public void GoBack() { try { browser.Back(); } catch { } }
    public void GoForward() { try { browser.Forward(); } catch { } }
    public void Reload() { try { browser.Reload(); } catch { } }
    public void OpenDevToolsWindow() { try { browser.ShowDevTools(); } catch { } }
    public void ShowPrintUI(CoreWebView2PrintDialogKind kind)
    {
        try { browser.GetBrowser()?.GetHost()?.Print(); } catch { }
    }

    public Task<bool> PrintToPdfAsync(string filePath, object settings)
    {
        try { return browser.PrintToPdfAsync(filePath, new PdfPrintSettings()); }
        catch { return Task.FromResult(false); }
    }

    public Task<string> ExecuteScriptAsync(string script)
    {
        if (!Settings.IsScriptEnabled) return Task.FromResult("null");
        try
        {
            return browser.EvaluateScriptAsync(script).ContinueWith(task =>
            {
                try
                {
                    var response = task.Result;
                    if (response == null || !response.Success) return "null";
                    return JsonSerializer.Serialize(response.Result);
                }
                catch { return "null"; }
            });
        }
        catch { return Task.FromResult("null"); }
    }

    public Task<string> AddScriptToExecuteOnDocumentCreatedAsync(string script)
    {
        string id = Guid.NewGuid().ToString("N");
        lock (documentScripts) documentScripts[id] = script;
        return Task.FromResult(id);
    }

    public void RemoveScriptToExecuteOnDocumentCreated(string id)
    {
        lock (documentScripts) documentScripts.Remove(id);
    }

    public void SetVirtualHostNameToFolderMapping(string hostName, string folderPath, CoreWebView2HostResourceAccessKind accessKind)
    {
        // 由 MapVirtualUrl 把 cg.newtab 映射到对应本地文件，无需 WebView2 主机映射。
    }

    public void AddWebResourceRequestedFilter(string uri, CoreWebView2WebResourceContext context)
    {
        lock (webResourceFilters) webResourceFilters.Add((uri ?? "*", context));
    }

    public void RemoveWebResourceRequestedFilter(string uri, CoreWebView2WebResourceContext context)
    {
        lock (webResourceFilters) webResourceFilters.RemoveAll(f => f.Uri == (uri ?? "*") && f.Context == context);
    }

    private static bool WildcardMatch(string pattern, string text)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "*") return true;
        try { return Regex.IsMatch(text ?? "", "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase); }
        catch { return false; }
    }

    internal IResourceHandler RaiseWebResourceRequested(string url, string method, string resourceType)
    {
        if (WebResourceRequested == null) return null;
        (string Uri, CoreWebView2WebResourceContext Context)[] filters;
        lock (webResourceFilters) filters = webResourceFilters.ToArray();
        if (filters.Length == 0) return null;
        CoreWebView2WebResourceContext ctx = resourceType switch
        {
            "MainFrame" => CoreWebView2WebResourceContext.Document,
            "SubFrame" => CoreWebView2WebResourceContext.Document,
            "Stylesheet" => CoreWebView2WebResourceContext.Stylesheet,
            "Image" => CoreWebView2WebResourceContext.Image,
            "Script" => CoreWebView2WebResourceContext.Script,
            "FontResource" => CoreWebView2WebResourceContext.Font,
            "XHR" => CoreWebView2WebResourceContext.XmlHttpRequest,
            _ => CoreWebView2WebResourceContext.Other
        };
        if (!filters.Any(f => (f.Context == CoreWebView2WebResourceContext.All || f.Context == ctx) && WildcardMatch(f.Uri, url))) return null;
        var args = new CoreWebView2WebResourceRequestedEventArgs { Uri = url, Method = method ?? "GET", ResourceContext = ctx };
        try { WebResourceRequested(this, args); } catch (Exception ex) { AppLog.Write("CEF-WR", ex.Message); }
        var resp = args.Response;
        if (resp == null) return null;
        byte[] bytes = Array.Empty<byte>();
        if (resp.Content != null)
        {
            using var ms = new MemoryStream();
            try { resp.Content.CopyTo(ms); bytes = ms.ToArray(); } catch { }
        }
        var handler = new ResourceHandler(resp.ContentType ?? "application/octet-stream", new MemoryStream(bytes),
            autoDisposeStream: true, "UTF-8")
        {
            StatusCode = resp.StatusCode,
            StatusText = resp.ReasonPhrase ?? "OK",
            ResponseLength = bytes.Length
        };
        foreach (var kv in resp.Headers) handler.Headers[kv.Key] = kv.Value;
        return handler;
    }

    public async Task<string> CallDevToolsProtocolMethodAsync(string methodName, string parametersJson)
    {
        try
        {
            if (methodName == "Page.getLayoutMetrics")
            {
                string metrics = await ExecuteScriptAsync("JSON.stringify({width:Math.max(document.documentElement.scrollWidth,document.body?document.body.scrollWidth:0),height:Math.max(document.documentElement.scrollHeight,document.body?document.body.scrollHeight:0)})");
                using var doc = JsonDocument.Parse(metrics);
                string inner = doc.RootElement.GetString() ?? "{}";
                using var size = JsonDocument.Parse(inner);
                double w = size.RootElement.TryGetProperty("width", out var ww) ? ww.GetDouble() : 0;
                double h = size.RootElement.TryGetProperty("height", out var hh) ? hh.GetDouble() : 0;
                return "{\"contentSize\":{\"width\":" + w.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"height\":" + h.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}";
            }
            if (methodName == "Page.captureScreenshot")
            {
                bool beyond = parametersJson != null && parametersJson.Contains("captureBeyondViewport\":true");
                byte[] bytes = await browser.CaptureScreenshotAsync(captureBeyondViewport: beyond);
                return "{\"data\":\"" + Convert.ToBase64String(bytes) + "\"}";
            }
            if (methodName == "Page.captureSnapshot")
            {
                string html = await ExecuteScriptAsync("document.documentElement.outerHTML");
                return "{\"data\":" + html + "}";
            }
        }
        catch (Exception ex) { AppLog.Write("CEF-CDP", methodName + "：" + ex.Message); }
        return "{}";
    }

    public async Task CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat format, IRandomAccessStream stream)
    {
        byte[] bytes = await browser.CaptureScreenshotAsync();
        if (bytes == null || bytes.Length == 0) return;
        stream.Seek(0);
        stream.WriteAsync(bytes.AsBuffer()).AsTask().GetAwaiter().GetResult();
    }

    private static string NewTabDir => Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "newtab");

    private static string MapVirtualUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        if (url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
        {
            string rest = url.Substring("chrome-extension://".Length);
            int q = rest.IndexOfAny(new[] { '?', '#' });
            string path = q >= 0 ? rest.Substring(0, q) : rest;
            string suffix = q >= 0 ? rest.Substring(q) : "";
            return CefExtensionEngine.ToVirtualUrl(path.Split('/')[0],
                path.Split(new[] { '/' }, 2).ElementAtOrDefault(1) ?? "") + suffix;
        }
        if (url.StartsWith("https://cg.newtab/", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("http://cg.newtab/", StringComparison.OrdinalIgnoreCase))
        {
            string rel = url.Substring(url.IndexOf("cg.newtab/", StringComparison.OrdinalIgnoreCase) + "cg.newtab/".Length);
            string dir = NewTabDir;
            string file = Path.GetFullPath(Path.Combine(dir, rel.Split('?', '#')[0].Replace('/', Path.DirectorySeparatorChar)));
            if (file.StartsWith(dir, StringComparison.OrdinalIgnoreCase) && File.Exists(file))
                return "file:///" + file.Replace(Path.DirectorySeparatorChar, '/');
        }
        return url;
    }

    private static string UnmapVirtualUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        string extPrefix = CefExtensionEngine.VirtualOrigin + "/";
        if (url.StartsWith(extPrefix, StringComparison.OrdinalIgnoreCase))
            return "chrome-extension://" + url.Substring(extPrefix.Length);
        if (!url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase)) return null;
        string dir = NewTabDir.Replace(Path.DirectorySeparatorChar, '/');
        string prefix = "file:///" + dir.TrimStart('/');
        if (!url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string rel = url.Substring(prefix.Length).TrimStart('/');
        return "https://cg.newtab/" + rel;
    }

    private sealed class CefRequestHandler : RequestHandler
    {
        private readonly CoreWebView2 owner;
        public CefRequestHandler(CoreWebView2 owner) => this.owner = owner;
        protected override IResourceRequestHandler GetResourceRequestHandler(IWebBrowser chromiumWebBrowser, IBrowser browser,
            IFrame frame, IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
        {
            if (isNavigation && Trace) AppLog.Write("CEF-REQ", "NAV " + request.Url);
            return new CefResourceRequestHandler(owner, requestInitiator ?? "");
        }

        protected override bool OnCertificateError(IWebBrowser chromiumWebBrowser, IBrowser browser, CefErrorCode certError,
            string requestUrl, ISslInfo sslInfo, IRequestCallback callback)
        {
            AppLog.Write("CEF-CERT", "OnCertificateError " + certError + " url=" + requestUrl);
            var args = new CoreWebView2ServerCertificateErrorDetectedEventArgs
            {
                Action = CoreWebView2ServerCertificateErrorAction.Cancel
            };
            var dispatcher = MainWindow.Current?.DispatcherQueue;
            if (dispatcher != null)
            {
                dispatcher.TryEnqueue(() =>
                {
                    try { owner.ServerCertificateErrorDetected?.Invoke(owner, args); }
                    finally { try { callback.Continue(args.Action == CoreWebView2ServerCertificateErrorAction.AlwaysAllow); } catch { } }
                });
            }
            else callback.Continue(false);
            return true;
        }
    }

    private sealed class CefResourceRequestHandler : ResourceRequestHandler
    {
        private readonly CoreWebView2 owner;
        private readonly string requestInitiator;
        public CefResourceRequestHandler(CoreWebView2 owner, string initiator)
        {
            this.owner = owner;
            this.requestInitiator = initiator ?? "";
        }

        private static bool IsThirdPartyRequest(string url, string initiator)
        {
            if (string.IsNullOrWhiteSpace(initiator)) return false;
            try
            {
                string target = new Uri(url).Host.ToLowerInvariant();
                string source = new Uri(initiator).Host.ToLowerInvariant();
                if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(source)) return false;
                return !(target.Equals(source, StringComparison.Ordinal) ||
                         target.EndsWith("." + source, StringComparison.Ordinal) ||
                         source.EndsWith("." + target, StringComparison.Ordinal));
            }
            catch { return false; }
        }

        protected override IResourceHandler GetResourceHandler(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IRequest request)
        {
            string url = request?.Url ?? "";
            if (url.Contains("__cg_msg", StringComparison.OrdinalIgnoreCase))
                return CefExtensionRuntime.HandleBridgeRequest(url, request.PostData, chromiumWebBrowser, browser, frame);
            if (url.IndexOf("__cg_asset", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var assetQuery = new System.Collections.Specialized.NameValueCollection();
                try { assetQuery = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query); } catch { }
                string assetExtId = assetQuery["extId"] ?? "";
                string assetPath = assetQuery["p"] ?? "";
                var assetHandler = CefExtensionEngine.CreateResourceHandler(frame,
                    "chrome-extension://" + assetExtId + "/" + assetPath, owner.currentUrl);
                if (assetHandler is CefSharp.ResourceHandler corsHandler)
                {
                    corsHandler.Headers["Access-Control-Allow-Origin"] = "*";
                    corsHandler.Headers["Cache-Control"] = "no-store";
                }
                return assetHandler;
            }
            // chrome-extension 是 Chromium 内部保留方案，CefSettings.RegisterScheme 不一定生效；
            // 统一在主浏览器 RequestHandler 中接管扩展资源，确保后台页、popup、选项页与 chrome.runtime.getURL 可用。
            if (CefExtensionEngine.TryParseVirtualUrl(url, out var extId, out var relative))
            {
                var extHandler = CefExtensionEngine.CreateResourceHandler(frame,
                    "chrome-extension://" + extId + "/" + relative, owner.currentUrl);
                // 宿主网页通过 fetch 按需加载 content_scripts，虚拟源响应必须带 CORS 头，否则会被同源策略拦截。
                if (extHandler is CefSharp.ResourceHandler corsHandler)
                {
                    corsHandler.Headers["Access-Control-Allow-Origin"] = "*";
                    corsHandler.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                    corsHandler.Headers["Access-Control-Allow-Headers"] = "*";
                }
                return extHandler;
            }
            return owner.RaiseWebResourceRequested(url, request?.Method, request?.ResourceType.ToString() ?? "");
        }

        protected override CefReturnValue OnBeforeResourceLoad(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IRequest request, IRequestCallback callback)
        {
            try
            {
                string url = request.Url;
                string virtualMapped = MapVirtualUrl(url);
                if (!string.Equals(virtualMapped, url, StringComparison.OrdinalIgnoreCase))
                {
                    request.Url = virtualMapped;
                    url = virtualMapped;
                }
                // 扩展内部请求不受广告/DNR 规则拦截，避免后台页、popup 与桥消息被误杀。
                if (url.Contains("__cg_msg", StringComparison.OrdinalIgnoreCase) ||
                    url.Contains("__cg_asset", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith(CefExtensionEngine.VirtualOrigin + "/", StringComparison.OrdinalIgnoreCase))
                    return CefReturnValue.Continue;
                string resourceType = request.ResourceType.ToString();
                var dnr = CefExtensionRuntime.EvaluateRequestEx(url, request.Method, resourceType, requestInitiator, owner.currentUrl);
                if (dnr.Block)
                {
                    if (Trace) AppLog.Write("CEF-REQ", "BLOCK-EXT " + url);
                    if (Uri.TryCreate(url, UriKind.Absolute, out var dnrUri))
                        AdBlocker.Record(dnrUri, AdBlocker.IsTracker(dnrUri));
                    else ProtectionStats.Increment(ProtectionStats.Kind.Ad);
                    return CefReturnValue.Cancel;
                }
                if (dnr.UpgradeScheme && Uri.TryCreate(url, UriKind.Absolute, out var upgradeUri) && upgradeUri.Scheme == "http")
                {
                    string upgraded = "https://" + upgradeUri.Host +
                        (upgradeUri.IsDefaultPort ? "" : ":" + upgradeUri.Port) + upgradeUri.PathAndQuery;
                    if (Trace) AppLog.Write("CEF-REQ", "UPGRADE-EXT " + url + " -> " + upgraded);
                    url = upgraded;
                    request.Url = upgraded;
                }
                bool isNav = request.ResourceType == ResourceType.MainFrame || request.ResourceType == ResourceType.SubFrame;
                if (MainWindow.Current?.HttpsUpgradeEnabled == true && isNav &&
                    Uri.TryCreate(url, UriKind.Absolute, out var navUri) && navUri.Scheme == "http" &&
                    !navUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                    !navUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase))
                {
                    string upgradedNav = "https://" + navUri.Host +
                        (navUri.IsDefaultPort ? "" : ":" + navUri.Port) + navUri.PathAndQuery;
                    if (Trace) AppLog.Write("CEF-REQ", "UPGRADE-HTTPS " + url + " -> " + upgradedNav);
                    url = upgradedNav;
                    request.Url = upgradedNav;
                }
                if (!string.IsNullOrWhiteSpace(dnr.RedirectUrl))
                {
                    if (Trace) AppLog.Write("CEF-REQ", "REDIRECT-EXT " + url + " -> " + dnr.RedirectUrl);
                    request.Url = dnr.RedirectUrl;
                    return CefReturnValue.Continue;
                }
                if (dnr.RequestHeaderMods.Count > 0)
                {
                    var headers = request.Headers;
                    if (headers != null)
                    {
                        foreach (var (name, value, operation) in dnr.RequestHeaderMods)
                        {
                            if (operation == "remove") headers.Remove(name);
                            else if (operation == "append") headers[name] = (headers[name] == null ? "" : headers[name] + ", ") + value;
                            else headers[name] = value;
                        }
                        request.Headers = headers;
                    }
                }
                CefExtensionRuntime.NotifyWebRequest("onBeforeRequest", url, request.Method, resourceType, 0, null, owner.currentUrl);
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
                {
                    if (AdBlocker.Enabled && AdBlocker.ShouldBlock(uri, out bool tracker) && !MainWindow.Current?.IsAdBlockExceptionForCef(uri.Host) == true)
                    {
                        if (Trace) AppLog.Write("CEF-REQ", "BLOCK-AD " + url);
                        AdBlocker.Record(uri, tracker);
                        return CefReturnValue.Cancel;
                    }
                }
                // 仅阻止第三方 Cookie：剥离跨站请求携带的 Cookie 请求头（入站 Set-Cookie 由 Chromium 启动开关处理）。
                if (MainWindow.Current?.CookiePolicy == "thirdparty" &&
                    IsThirdPartyRequest(url, requestInitiator))
                {
                    try
                    {
                        var headers = request.Headers;
                        if (headers != null && headers["Cookie"] != null)
                        {
                            headers.Remove("Cookie");
                            request.Headers = headers;
                        }
                    }
                    catch { }
                }
                string mapped = MapVirtualUrl(url);
                if (!string.Equals(mapped, url, StringComparison.Ordinal)) request.Url = mapped;
            }
            catch { }
            return CefReturnValue.Continue;
        }

        protected override bool OnResourceResponse(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IRequest request, IResponse response)
        {
            try
            {
                string url = request?.Url;
                string resourceType = request?.ResourceType.ToString() ?? "";
                int status = response?.StatusCode != null ? (int)response.StatusCode : 0;
                CefExtensionRuntime.NotifyWebRequest("onHeadersReceived", url, request?.Method, resourceType, status, null, owner.currentUrl);
                var mods = CefExtensionRuntime.GetResponseHeaderMods(url, resourceType, owner.currentUrl);
                if (mods.Count > 0 && response != null)
                {
                    var headers = response.Headers;
                    if (headers != null)
                    {
                        foreach (var (name, value) in mods) headers[name] = value;
                        response.Headers = headers;
                    }
                }
            }
            catch { }
            return false;
        }

        protected override void OnResourceLoadComplete(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IRequest request, IResponse response, UrlRequestStatus status, long receivedContentLength)
        {
            try
            {
                string url = request?.Url;
                string resourceType = request?.ResourceType.ToString() ?? "";
                int code = response?.StatusCode != null ? (int)response.StatusCode : 0;
                if (status == UrlRequestStatus.Success)
                    CefExtensionRuntime.NotifyWebRequest("onCompleted", url, request?.Method, resourceType, code, null, owner.currentUrl);
                else
                    CefExtensionRuntime.NotifyWebRequest("onErrorOccurred", url, request?.Method, resourceType, code, status.ToString(), owner.currentUrl);
            }
            catch { }
        }
    }

    private sealed class CefDisplayHandler : DisplayHandler
    {
        private readonly CoreWebView2 owner;
        public CefDisplayHandler(CoreWebView2 owner) => this.owner = owner;
        protected override void OnAddressChanged(IWebBrowser chromiumWebBrowser, AddressChangedEventArgs args)
        {
            // 替换 DisplayHandler 后 CefSharp 内置的 AddressChanged/TitleChanged 事件不再触发，
            // 必须在这里显式转发，否则标签页 URL/标题缓存停留在 about:blank，
            // chrome.tabs.query/getCurrent 等扩展 API 会拿到错误地址。
            base.OnAddressChanged(chromiumWebBrowser, args);
            owner.currentUrl = UnmapVirtualUrl(args.Address) ?? args.Address ?? owner.currentUrl;
            Dispatch(() => owner.SourceChanged?.Invoke(owner, null));
        }
        protected override void OnTitleChanged(IWebBrowser chromiumWebBrowser, TitleChangedEventArgs args)
        {
            base.OnTitleChanged(chromiumWebBrowser, args);
            owner.title = args.Title ?? "";
            Dispatch(() => owner.DocumentTitleChanged?.Invoke(owner, null));
        }
        protected override void OnFullscreenModeChange(IWebBrowser chromiumWebBrowser, IBrowser browser, bool fullscreen)
        {
            base.OnFullscreenModeChange(chromiumWebBrowser, browser, fullscreen);
            owner.containsFullScreenElement = fullscreen;
            Dispatch(() => owner.ContainsFullScreenElementChanged?.Invoke(owner, null));
        }
    }

    private sealed class CefDownloadHandler : DownloadHandler
    {
        private readonly CoreWebView2 owner;
        private readonly Dictionary<int, CoreWebView2DownloadOperation> ops = new();
        private readonly HashSet<int> cancelled = new();
        public CefDownloadHandler(CoreWebView2 owner) => this.owner = owner;

        protected override bool OnBeforeDownload(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IBeforeDownloadCallback callback)
        {
            var op = new CoreWebView2DownloadOperation { Uri = downloadItem.Url, TotalBytesToReceive = (ulong)Math.Max(0, downloadItem.TotalBytes), CanResume = true };
            ops[downloadItem.Id] = op;
            var args = new CoreWebView2DownloadStartingEventArgs { DownloadOperation = op, ResultFilePath = downloadItem.SuggestedFileName };
            var deferral = args.GetDeferral();
            bool finished = false;
            deferral.OnComplete = () =>
            {
                if (finished) return;
                finished = true;
                try
                {
                    if (args.Cancel || string.IsNullOrWhiteSpace(args.ResultFilePath))
                    {
                        // IBeforeDownloadCallback 无 Cancel，先导向临时路径，再在 OnDownloadUpdated 中取消。
                        cancelled.Add(downloadItem.Id);
                        try { callback.Continue(Path.Combine(Path.GetTempPath(), "cg-cancel-" + Guid.NewGuid().ToString("N")), false); } catch { }
                        return;
                    }
                    string path = args.ResultFilePath;
                    if (!Path.IsPathRooted(path))
                        path = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Downloads", path);
                    callback.Continue(path, showDialog: false);
                }
                catch { }
            };
            Dispatch(() =>
            {
                try { owner.DownloadStarting?.Invoke(owner, args); }
                catch { deferral.OnComplete = null; }
            });
            return true;
        }

        protected override void OnDownloadUpdated(IWebBrowser chromiumWebBrowser, IBrowser browser, DownloadItem downloadItem, IDownloadItemCallback callback)
        {
            if (cancelled.Remove(downloadItem.Id))
            {
                try { callback.Cancel(); } catch { }
                try { if (!string.IsNullOrEmpty(downloadItem.FullPath)) File.Delete(downloadItem.FullPath); } catch { }
                return;
            }
            if (!ops.TryGetValue(downloadItem.Id, out var op))
            {
                op = new CoreWebView2DownloadOperation { Uri = downloadItem.Url, CanResume = true };
                ops[downloadItem.Id] = op;
            }
            if (System.Threading.Interlocked.Exchange(ref op.CancelRequested, 0) == 1)
            {
                cancelled.Add(downloadItem.Id);
                try { callback.Cancel(); } catch { }
                return;
            }
            if (System.Threading.Interlocked.Exchange(ref op.PauseRequested, 0) == 1)
            {
                try { callback.Pause(); } catch { }
            }
            else if (System.Threading.Interlocked.Exchange(ref op.ResumeRequested, 0) == 1)
            {
                try { callback.Resume(); } catch { }
            }
            op.CanResume = downloadItem.IsInProgress || downloadItem.IsInterrupted;
            op.BytesReceived = (ulong)Math.Max(0, downloadItem.ReceivedBytes);
            op.TotalBytesToReceive = (ulong)Math.Max(0, downloadItem.TotalBytes);
            op.InterruptReason = downloadItem.InterruptReason.ToString();
            op.State = downloadItem.IsComplete ? CoreWebView2DownloadState.Completed
                : downloadItem.IsCancelled || downloadItem.IsInterrupted ? CoreWebView2DownloadState.Interrupted
                : CoreWebView2DownloadState.InProgress;
            Dispatch(() => { op.RaiseProgress(); op.RaiseState(); });
            if (op.State != CoreWebView2DownloadState.InProgress) ops.Remove(downloadItem.Id);
        }
    }

    private sealed class CefLifeSpanHandler : LifeSpanHandler
    {
        private readonly CoreWebView2 owner;
        public CefLifeSpanHandler(CoreWebView2 owner) => this.owner = owner;
        protected override bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, string targetUrl,
            string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture, IPopupFeatures popupFeatures,
            IWindowInfo windowInfo, IBrowserSettings browserSettings, ref bool noJavascriptAccess, out IWebBrowser newBrowser)
        {
            newBrowser = null;
            Dispatch(() =>
            {
                var args = new CoreWebView2NewWindowRequestedEventArgs { Uri = targetUrl };
                owner.NewWindowRequested?.Invoke(owner, args);
                if (!args.Handled) MainWindow.Current?.OpenNewTabFromCef(targetUrl);
            });
            return true;
        }
    }

    private sealed class CefPermissionHandler : PermissionHandler
    {
        private readonly CoreWebView2 owner;
        public CefPermissionHandler(CoreWebView2 owner) => this.owner = owner;
        protected override bool OnShowPermissionPrompt(IWebBrowser chromiumWebBrowser, IBrowser browser, ulong promptId,
            string requestingUrl, PermissionRequestType requestType, IPermissionPromptCallback callback)
        {
            string kind = requestType.ToString();
            var args = new CoreWebView2PermissionRequestedEventArgs { Uri = requestingUrl, PermissionKind = kind };
            args.SetCompletion(() =>
            {
                try { callback.Continue(args.State == CoreWebView2PermissionState.Allow ? PermissionRequestResult.Accept : PermissionRequestResult.Deny); }
                catch { }
            });
            Dispatch(() =>
            {
                try { owner.PermissionRequested?.Invoke(owner, args); }
                catch { args.CompleteDeferral(); }
            });
            return true;
        }
    }

    private sealed class CefWebMenuHandler : ContextMenuHandler
    {
        private const int QrCommand = 26501;
        private const int ShotCommand = 26502;
        private const int ExtensionMenuBase = 26600;
        private readonly CoreWebView2 owner;
        private readonly Dictionary<int, (string ExtId, string ItemId)> extensionCommands = new();
        public CefWebMenuHandler(CoreWebView2 owner) => this.owner = owner;

        protected override void OnBeforeContextMenu(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, IMenuModel model)
        {
            if (!owner.Settings.AreDefaultContextMenusEnabled) { model.Clear(); return; }
            Dispatch(() => owner.ContextMenuRequested?.Invoke(owner, new CoreWebView2ContextMenuRequestedEventArgs()));
            extensionCommands.Clear();
            string pageUrl = parameters?.PageUrl ?? frame?.Url ?? "";
            var items = CefExtensionRuntime.GetContextMenuItems();
            if (items.Count > 0 && !string.IsNullOrWhiteSpace(pageUrl))
            {
                model.AddSeparator();
                int cmd = ExtensionMenuBase;
                foreach (var item in items)
                {
                    if (!string.IsNullOrEmpty(item.ParentId)) continue;
                    if (!item.Contexts.Contains("page", StringComparison.OrdinalIgnoreCase) &&
                        !item.Contexts.Contains("all", StringComparison.OrdinalIgnoreCase)) continue;
                    extensionCommands[cmd] = (item.ExtId, item.Id);
                    model.AddItem((CefMenuCommand)cmd, item.Title);
                    cmd++;
                }
            }
            model.AddSeparator();
            model.AddItem((CefMenuCommand)QrCommand, "为此页面创建 QR Code");
            model.AddItem((CefMenuCommand)ShotCommand, "截图");
        }

        protected override bool OnContextMenuCommand(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame,
            IContextMenuParams parameters, CefMenuCommand commandId, CefEventFlags eventFlags)
        {
            if ((int)commandId == QrCommand) { Dispatch(() => MainWindow.Current?.RunQrCode()); return true; }
            if ((int)commandId == ShotCommand) { Dispatch(() => MainWindow.Current?.RunScreenshot()); return true; }
            if (extensionCommands.TryGetValue((int)commandId, out var entry))
            {
                CefExtensionRuntime.FireContextMenuCommand(entry.ExtId, entry.ItemId,
                    parameters?.PageUrl ?? frame?.Url ?? "", parameters?.SelectionText ?? "");
                return true;
            }
            return false;
        }
    }

    private sealed class CefRenderMessageHandler : IRenderProcessMessageHandler
    {
        private readonly CoreWebView2 owner;
        public CefRenderMessageHandler(CoreWebView2 owner) => this.owner = owner;
        public void OnContextCreated(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame)
        {
            try
            {
                string tabUrl = browser?.MainFrame?.Url ?? owner.currentUrl;
                string extScript = CefExtensionEngine.BuildDocumentScript(frame.Url, frame.IsMain, tabUrl);
                if (!string.IsNullOrWhiteSpace(extScript))
                {
                    if (Trace) AppLog.Write("CEF-EXT", "注入文档脚本 url=" + frame.Url + " len=" + extScript.Length);
                    if (System.Environment.GetEnvironmentVariable("CHAOGUANG_DUMP_EXT_SCRIPT") == "1" && frame.IsMain)
                    {
                        try { System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cg-ext-script-dump.js"), extScript, System.Text.Encoding.UTF8); } catch { }
                    }
                    frame.ExecuteJavaScriptAsync(extScript);
                }
            }
            catch (Exception ex) { AppLog.Write("CEF-EXT", "注入扩展脚本失败：" + ex.Message); }
            if (!owner.Settings.IsScriptEnabled) return;
            string[] scripts;
            lock (owner.documentScripts) scripts = owner.documentScripts.Values.ToArray();
            foreach (var script in scripts)
            {
                try { frame.ExecuteJavaScriptAsync(script); } catch { }
            }
            if (owner.muted)
            {
                try
                {
                    frame.ExecuteJavaScriptAsync("(function(){function apply(){document.querySelectorAll('video,audio').forEach(function(e){try{e.muted=true;e.volume=0;}catch(_){}});}" +
                        "apply();if(window.MutationObserver){new MutationObserver(apply).observe(document.documentElement||document,{childList:true,subtree:true});}})();");
                }
                catch { }
            }
        }
        public void OnContextReleased(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame) { }
        public void OnFocusedNodeChanged(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IDomNode node) { }
        public void OnUncaughtException(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, JavascriptException exception)
        {
            try { AppLog.Write("CEF-JS", (frame?.Url ?? "") + " " + exception?.Message); } catch { }
        }
    }
}
