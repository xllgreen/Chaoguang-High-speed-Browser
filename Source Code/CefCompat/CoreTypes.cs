// CefSharp / CEF 内核兼容层：保持现有浏览器功能代码的类型契约，底层完全由 CefSharp 驱动。
using CefSharp;
using CefSharp.WinForms;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Foundation;

namespace Chaoguang.Desktop.Cef;

public enum CoreWebView2BrowsingDataKinds
{
    None = 0,
    BrowsingHistory = 1,
    DownloadHistory = 2,
    Cookies = 4,
    Cache = 8,
    DiskCache = 8,
    FileSystems = 16,
    IndexedDb = 32,
    LocalStorage = 64,
    AllProfile = 0x7FFFFFFF
}

public enum CoreWebView2CapturePreviewImageFormat { Png, Jpeg }
public enum CoreWebView2ContextMenuItemKind { Command, CheckBox, Radio, Separator, Submenu }
public enum CoreWebView2DownloadState { InProgress, Interrupted, Completed }
public enum CoreWebView2HostResourceAccessKind { Deny, Allow, DenyCors }
public enum CoreWebView2PermissionState { Default, Allow, Deny }
public enum CoreWebView2PrintDialogKind { Browser, PrintToPDF }
public enum CoreWebView2ServerCertificateErrorAction { Default, AlwaysAllow, Cancel }
public enum CoreWebView2WebResourceContext { All, Document, Stylesheet, Image, Script, XmlHttpRequest, Font, Media, Other }

public sealed class CoreWebView2Deferral
{
    private bool completed;
    internal Action OnComplete { get; set; }
    public void Complete()
    {
        if (completed) return;
        completed = true;
        OnComplete?.Invoke();
    }
}

public sealed class CoreWebView2ContextMenuItem
{
    public string Name { get; set; }
    public string Label { get; set; }
    public CoreWebView2ContextMenuItemKind Kind { get; set; }
    public bool IsChecked { get; set; }
    public bool IsEnabled { get; set; } = true;
    public List<CoreWebView2ContextMenuItem> Children { get; } = new();
    public event EventHandler<object> CustomItemSelected;
    public void RaiseSelected() => CustomItemSelected?.Invoke(this, null);
}

public sealed class CoreWebView2ContextMenuRequestedEventArgs : EventArgs
{
    public List<CoreWebView2ContextMenuItem> MenuItems { get; set; } = new();
    public bool Handled { get; set; }
    public CoreWebView2Deferral GetDeferral() => new();
}

public sealed class CoreWebView2DownloadOperation
{
    public string Uri { get; set; } = "";
    public ulong BytesReceived { get; set; }
    public ulong TotalBytesToReceive { get; set; }
    public CoreWebView2DownloadState State { get; set; } = CoreWebView2DownloadState.InProgress;
    public string InterruptReason { get; set; } = "";
    public bool CanResume { get; set; }
    internal int PauseRequested;
    internal int ResumeRequested;
    internal int CancelRequested;
    public event TypedEventHandler<CoreWebView2DownloadOperation, object> BytesReceivedChanged;
    public event TypedEventHandler<CoreWebView2DownloadOperation, object> StateChanged;
    public void RaiseProgress() => BytesReceivedChanged?.Invoke(this, null);
    public void RaiseState() => StateChanged?.Invoke(this, null);
    public void Pause() { System.Threading.Interlocked.Exchange(ref PauseRequested, 1); State = CoreWebView2DownloadState.Interrupted; InterruptReason = "已暂停"; RaiseState(); }
    public void Resume() { System.Threading.Interlocked.Exchange(ref ResumeRequested, 1); State = CoreWebView2DownloadState.InProgress; InterruptReason = ""; RaiseState(); }
    public void Cancel() { System.Threading.Interlocked.Exchange(ref CancelRequested, 1); State = CoreWebView2DownloadState.Interrupted; InterruptReason = "用户取消"; RaiseState(); }
}

public sealed class CoreWebView2DownloadStartingEventArgs : EventArgs
{
    public CoreWebView2DownloadOperation DownloadOperation { get; set; } = new();
    public string ResultFilePath { get; set; } = "";
    public bool Cancel { get; set; }
    public bool Handled { get; set; }
    private CoreWebView2Deferral deferral;
    public CoreWebView2Deferral GetDeferral() => deferral ??= new CoreWebView2Deferral();
}

public sealed class CoreWebView2NavigationStartingEventArgs : EventArgs
{
    public string Uri { get; set; } = "";
    public bool Cancel { get; set; }
    public bool IsUserInitiated { get; set; }
}

public sealed class CoreWebView2NavigationCompletedEventArgs : EventArgs
{
    public bool IsSuccess { get; set; }
    public int HttpStatusCode { get; set; }
    public string WebErrorStatus { get; set; } = "";
}

public sealed class CoreWebView2NewWindowRequestedEventArgs : EventArgs
{
    public string Uri { get; set; } = "";
    public bool Handled { get; set; }
}

public sealed class CoreWebView2PermissionRequestedEventArgs : EventArgs
{
    public string Uri { get; set; } = "";
    public string PermissionKind { get; set; } = "";
    public CoreWebView2PermissionState State { get; set; } = CoreWebView2PermissionState.Default;
    public bool Handled { get; set; }
    private CoreWebView2Deferral deferral;
    public CoreWebView2Deferral GetDeferral() => deferral ??= new CoreWebView2Deferral();
    internal void SetCompletion(Action action) => deferral = new CoreWebView2Deferral { OnComplete = action };
    internal void CompleteDeferral() => deferral?.Complete();
}

public sealed class CoreWebView2ServerCertificateErrorDetectedEventArgs : EventArgs
{
    public CoreWebView2ServerCertificateErrorAction Action { get; set; } = CoreWebView2ServerCertificateErrorAction.Default;
}

public sealed class CoreWebView2WebMessageReceivedEventArgs : EventArgs
{
    public string Source { get; set; } = "";
    public string WebMessageAsJson { get; set; } = "";
    public string WebMessageAsString { get; set; } = "";
    public string TryGetWebMessageAsString() => WebMessageAsString;
}

public sealed class CoreWebView2WebResourceResponse
{
    public System.IO.Stream Content { get; set; }
    public int StatusCode { get; set; } = 200;
    public string ReasonPhrase { get; set; } = "OK";
    public string ContentType { get; set; } = "application/octet-stream";
    public System.Collections.Generic.Dictionary<string, string> Headers { get; } = new(System.StringComparer.OrdinalIgnoreCase);
}

public sealed class CoreWebView2WebResourceRequestedEventArgs : EventArgs
{
    public string Uri { get; set; } = "";
    public string Method { get; set; } = "GET";
    public CoreWebView2WebResourceContext ResourceContext { get; set; } = CoreWebView2WebResourceContext.All;
    public CoreWebView2WebResourceResponse Response { get; set; }
    public CoreWebView2WebResourceResponse GetResponse() => Response;
    public void SetResponse(CoreWebView2WebResourceResponse response) => Response = response;
}

public sealed class CoreWebView2Settings
{
    public bool IsZoomControlEnabled { get; set; } = true;
    public bool AreDefaultContextMenusEnabled { get; set; } = true;
    public bool AreDefaultScriptDialogsEnabled { get; set; } = true;
    public bool IsScriptEnabled { get; set; } = true;
    public bool IsWebMessageEnabled { get; set; } = true;
}

public sealed class CoreWebView2Cookie
{
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Path { get; set; } = "/";
    public DateTime? Expires { get; set; }
    public bool IsHttpOnly { get; set; }
    public bool IsSecure { get; set; }
    public bool IsSession { get; set; }
    public string SameSite { get; set; } = "Lax";
}

public sealed class CoreWebView2CookieManager
{
    private readonly Func<IRequestContext> contextResolver;
    internal CoreWebView2CookieManager(Func<IRequestContext> contextResolver) => this.contextResolver = contextResolver;

    private ICookieManager Manager => contextResolver()?.GetCookieManager(null);

    public async Task<IReadOnlyList<CoreWebView2Cookie>> GetCookiesAsync(string uri)
    {
        var result = new List<CoreWebView2Cookie>();
        try
        {
            var manager = Manager;
            if (manager == null) return result;
            var collector = new CookieCollector(result);
            manager.VisitUrlCookies(uri, true, collector);
            await collector.Completion.Task;
        }
        catch (Exception ex) { AppLog.Write("CEF-COOKIE", "读取 Cookie 失败：" + ex.Message); }
        return result;
    }

    /// <summary>枚举整个 request context 的 Cookie（chrome.cookies.getAll 无 url 过滤时使用）。</summary>
    public async Task<IReadOnlyList<CoreWebView2Cookie>> GetAllCookiesAsync()
    {
        var result = new List<CoreWebView2Cookie>();
        try
        {
            var manager = Manager;
            if (manager == null) return result;
            var collector = new CookieCollector(result);
            manager.VisitAllCookies(collector);
            await collector.Completion.Task;
        }
        catch (Exception ex) { AppLog.Write("CEF-COOKIE", "枚举 Cookie 失败：" + ex.Message); }
        return result;
    }

    public async Task<bool> SetCookieAsync(CoreWebView2Cookie cookie)
    {
        if (cookie == null || string.IsNullOrWhiteSpace(cookie.Url)) return false;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var manager = Manager;
            if (manager == null) return false;
            var native = new CefSharp.Cookie
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                Expires = cookie.Expires,
                Secure = cookie.IsSecure,
                HttpOnly = cookie.IsHttpOnly,
                SameSite = MapSameSite(cookie.SameSite)
            };
            manager.SetCookie(cookie.Url, native, new SetCookieCallback(completion));
        }
        catch (Exception ex)
        {
            AppLog.Write("CEF-COOKIE", "设置 Cookie 失败：" + ex.Message);
            return false;
        }
        return await completion.Task;
    }

    private static CefSharp.Enums.CookieSameSite MapSameSite(string value) => (value ?? "").ToLowerInvariant() switch
    {
        "strict" => CefSharp.Enums.CookieSameSite.StrictMode,
        "no_restriction" or "none" => CefSharp.Enums.CookieSameSite.NoRestriction,
        "unspecified" or "" => CefSharp.Enums.CookieSameSite.Unspecified,
        _ => CefSharp.Enums.CookieSameSite.LaxMode
    };

    private sealed class SetCookieCallback : ISetCookieCallback
    {
        private readonly TaskCompletionSource<bool> completion;
        public SetCookieCallback(TaskCompletionSource<bool> completion) => this.completion = completion;
        public bool IsDisposed { get; private set; }
        public void OnComplete(bool success) { completion.TrySetResult(success); Dispose(); }
        public void Dispose() { IsDisposed = true; completion.TrySetResult(false); }
    }

    public void DeleteAllCookies()
    {
        try { Manager?.DeleteCookies(null, null, null); } catch { }
    }

    public void DeleteCookie(CoreWebView2Cookie cookie)
    {
        try { if (cookie != null) Manager?.DeleteCookies(cookie.Domain, cookie.Name, null); } catch { }
    }

    /// <summary>按条件遍历并删除 Cookie（ICookieVisitor.deleteCookie 直接由 CEF 删除）。</summary>
    public async Task<int> DeleteCookiesMatchingAsync(Func<CoreWebView2Cookie, bool> predicate)
    {
        int deleted = 0;
        try
        {
            var manager = Manager;
            if (manager == null) return 0;
            var collector = new CookieCollector(new List<CoreWebView2Cookie>(), cookie =>
            {
                if (predicate != null && !predicate(new CoreWebView2Cookie
                {
                    Name = cookie.Name,
                    Value = cookie.Value,
                    Domain = cookie.Domain,
                    Path = cookie.Path,
                    Expires = cookie.Expires,
                    IsHttpOnly = cookie.HttpOnly,
                    IsSecure = cookie.Secure,
                    IsSession = cookie.Expires == null,
                    SameSite = cookie.SameSite.ToString()
                })) return false;
                deleted++;
                return true;
            });
            manager.VisitAllCookies(collector);
            await collector.Completion.Task;
        }
        catch (Exception ex) { AppLog.Write("CEF-COOKIE", "按条件删除 Cookie 失败：" + ex.Message); }
        return deleted;
    }

    private sealed class CookieCollector : ICookieVisitor
    {
        private readonly List<CoreWebView2Cookie> target;
        private readonly Func<CefSharp.Cookie, bool> shouldDelete;
        public readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CookieCollector(List<CoreWebView2Cookie> target, Func<CefSharp.Cookie, bool> shouldDelete = null)
        {
            this.target = target;
            this.shouldDelete = shouldDelete;
        }
        public bool Visit(CefSharp.Cookie cookie, int count, int total, ref bool deleteCookie)
        {
            target.Add(new CoreWebView2Cookie
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = cookie.Path,
                Expires = cookie.Expires,
                IsHttpOnly = cookie.HttpOnly,
                IsSecure = cookie.Secure,
                IsSession = cookie.Expires == null,
                SameSite = cookie.SameSite.ToString()
            });
            deleteCookie = shouldDelete?.Invoke(cookie) == true;
            if (count + 1 >= total) Completion.TrySetResult(true);
            return true;
        }
        public void Dispose() => Completion.TrySetResult(true);
    }
}

// CEF 扩展兼容外观：实际由 CefExtensionEngine 解包 CRX、注入 content_scripts 并提供 chrome-extension:// 资源。
public sealed class CoreWebView2BrowserExtension
{
    internal CefExtensionInfo Info { get; }
    public string Id => Info?.Id ?? "";
    public string Name => Info?.Name ?? "";
    public bool IsEnabled => Info?.Enabled ?? false;

    internal CoreWebView2BrowserExtension(CefExtensionInfo info) => Info = info;

    public Task EnableAsync(bool enabled)
    {
        if (Info == null) return Task.CompletedTask;
        Info.Enabled = enabled;
        return MainWindow.Current?.SetCefExtensionEnabledAsync(Info.Id, enabled) ?? Task.CompletedTask;
    }

    public Task RemoveAsync() =>
        MainWindow.Current?.RemoveCefExtensionAsync(Info?.Id) ?? Task.CompletedTask;
}

public sealed class CoreWebView2Profile
{
    private readonly CoreWebView2CookieManager cookieManager;
    internal CoreWebView2Profile(CoreWebView2CookieManager cookieManager) => this.cookieManager = cookieManager;
    public CoreWebView2CookieManager CookieManager => cookieManager;
    public Task<IReadOnlyList<CoreWebView2BrowserExtension>> GetBrowserExtensionsAsync()
    {
        CefExtensionEngine.EnsureLoaded(true);
        IReadOnlyList<CoreWebView2BrowserExtension> list = CefExtensionEngine.Extensions
            .Select(info => (CoreWebView2BrowserExtension)new CoreWebView2BrowserExtension(info)).ToList();
        return Task.FromResult(list);
    }
    public async Task<CoreWebView2BrowserExtension> AddBrowserExtensionAsync(string folder)
    {
        var info = await (MainWindow.Current?.RegisterCefExtensionFolderAsync(folder) ?? Task.FromResult<CefExtensionInfo>(null));
        return info == null ? null : new CoreWebView2BrowserExtension(info);
    }
    public Task ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds kinds) => ClearBrowsingDataAsync(kinds, DateTime.MinValue, DateTime.MaxValue);

    public async Task ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds kinds, DateTime startTime, DateTime endTime)
    {
        bool all = kinds == CoreWebView2BrowsingDataKinds.AllProfile;
        bool cookies = all || (kinds & CoreWebView2BrowsingDataKinds.Cookies) != 0;
        bool cache = all || (kinds & (CoreWebView2BrowsingDataKinds.Cache | CoreWebView2BrowsingDataKinds.DiskCache)) != 0;
        if (cookies)
        {
            if (startTime == DateTime.MinValue && endTime == DateTime.MaxValue)
                cookieManager.DeleteAllCookies();
            else
                await cookieManager.DeleteCookiesMatchingAsync(c =>
                    c.Expires == null || (c.Expires >= startTime && c.Expires <= endTime));
        }
        if (cache || cookies) DeleteLocalCefStorage(cache, cookies);
    }

    private static void DeleteLocalCefStorage(bool cache, bool siteData)
    {
        try
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
            var dirs = new List<string>();
            if (cache) { dirs.Add("Cache"); dirs.Add("Code Cache"); dirs.Add("GPUCache"); }
            if (siteData) { dirs.Add("Local Storage"); dirs.Add("Session Storage"); dirs.Add("IndexedDB"); }
            int removed = 0;
            foreach (var rel in dirs)
            {
                string dir = Path.Combine(root, rel);
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(file); removed++; } catch { /* 正在使用的文件跳过 */ }
                }
            }
            AppLog.Write("CEF-DATA", "清理本地缓存/站点数据文件：" + removed + " 个");
        }
        catch (Exception ex) { AppLog.Write("CEF-DATA", "清理本地缓存失败：" + ex.Message); }
    }
}

public sealed class CoreWebView2EnvironmentOptions
{
    public string AdditionalBrowserArguments { get; set; } = "";
    public bool AreBrowserExtensionsEnabled { get; set; }
    public string Language { get; set; } = "";
    public CoreWebView2EnvironmentOptions() { }
    public CoreWebView2EnvironmentOptions(string additionalBrowserArguments = null, string language = null,
        string targetCompatibleBrowserVersion = null, bool allowSingleSignOnUsingOSPrimaryAccount = false,
        List<object> customSchemeRegistrations = null)
    {
        AdditionalBrowserArguments = additionalBrowserArguments ?? "";
        Language = language ?? "";
    }
}

public sealed class CoreWebView2Environment
{
    private static readonly object InitGate = new();
    private static bool initialized;
    public string UserDataFolder { get; }
    public CoreWebView2EnvironmentOptions Options { get; }
    internal IRequestContext RequestContext { get; }

    private CoreWebView2Environment(string userDataFolder, CoreWebView2EnvironmentOptions options, IRequestContext context)
    {
        UserDataFolder = userDataFolder;
        Options = options ?? new CoreWebView2EnvironmentOptions();
        RequestContext = context;
    }

    public static Task<CoreWebView2Environment> CreateWithOptionsAsync(string browserExecutableFolder, string userDataFolder,
        CoreWebView2EnvironmentOptions options)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
        string cache = string.IsNullOrWhiteSpace(userDataFolder) ? root : Path.GetFullPath(userDataFolder);
        Directory.CreateDirectory(cache);

        lock (InitGate)
        {
            if (!initialized)
            {
                var settings = new CefSharp.WinForms.CefSettings
                {
                    RootCachePath = root,
                    CachePath = cache,
                    Locale = AppLanguage.Current,
                    PersistSessionCookies = true,
                    // 使用窗口化渲染：CEF 直接绘制到嵌入 WinUI 的子 HWND，避免离屏渲染导致页面空白。
                    WindowlessRenderingEnabled = false,
                    LogSeverity = LogSeverity.Disable,
                    BrowserSubprocessPath = ""
                };
                settings.CefCommandLineArgs["lang"] = AppLanguage.Current;
                // 嵌入 WinUI 3 子 HWND 时，Chromium 的原生窗口遮挡检测会误判为被覆盖而停止绘制。
                // 其余后台节流保持开启，配合 5 分钟标签休眠降低后台 CPU / 内存占用。
                settings.CefCommandLineArgs["disable-features"] = "CalculateNativeWinOcclusion";
                settings.CefCommandLineArgs["disable-backgrounding-occluded-windows"] = "1";
                // 与 Edge 一致使用按站点实例隔离的渲染进程：不再启用 --process-per-site，
                // 避免某个页面/iframe 崩溃时连带杀死同域名的所有标签页；
                // 也不再硬限制 V8 堆为 512MB，防止大型网页触发 OOM 白屏。
                settings.CefCommandLineArgs.Remove("process-per-site");
                settings.CefCommandLineArgs.Remove("js-flags");
                // 有上限的磁盘缓存加速重复访问，同时禁止后台网络请求抢占前台带宽。
                settings.CefCommandLineArgs["disk-cache-size"] = "209715200";
                settings.CefCommandLineArgs["disable-background-networking"] = "1";
                // 扩展资源经 127.0.0.1 虚拟源提供，HTTPS 页面加载卡牌图片/图标时需允许混合内容。
                settings.CefCommandLineArgs["allow-running-insecure-content"] = "1";
                settings.CefCommandLineArgs["allow-insecure-localhost"] = "1";
                string candidate = Path.Combine(AppContext.BaseDirectory, "CefSharp.BrowserSubprocess.exe");
                if (!File.Exists(candidate)) candidate = Path.Combine(AppContext.BaseDirectory, "win-x64", "CefSharp.BrowserSubprocess.exe");
                if (File.Exists(candidate)) settings.BrowserSubprocessPath = candidate;
                var extra = options?.AdditionalBrowserArguments ?? "";
                if (!string.IsNullOrWhiteSpace(extra))
                {
                    foreach (var arg in extra.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int eq = arg.IndexOf('=');
                        if (eq > 0) settings.CefCommandLineArgs[arg.Substring(0, eq)] = arg.Substring(eq + 1);
                        else settings.CefCommandLineArgs[arg] = "1";
                    }
                }
                if (Environment.GetEnvironmentVariable("CHAOGUANG_CEF_LOG") == "1")
                {
                    settings.LogSeverity = LogSeverity.Verbose;
                    settings.LogFile = Path.Combine(root, "cef-debug.log");
                }
                settings.RegisterScheme(new CefCustomScheme
                {
                    SchemeName = "chrome-extension",
                    IsStandard = true,
                    IsSecure = true,
                    IsCorsEnabled = true,
                    IsFetchEnabled = true,
                    SchemeHandlerFactory = new CefExtensionSchemeHandlerFactory()
                });
                RepairCorruptProfileJson(root);
                if (!CefSharp.Cef.Initialize(settings, performDependencyCheck: false))
                    AppLog.Write("CEF-EXT", "CEF 初始化失败（chrome-extension 自定义方案可能未被接受）");
                initialized = true;
            }
        }

        IRequestContext context = CefSharp.Cef.GetGlobalRequestContext();
        // 独立容器 / 隐私配置：创建带独立 CachePath 的 RequestContext（必须为 RootCachePath 的子目录）。
        string fullCache = Path.GetFullPath(cache);
        string fullRoot = Path.GetFullPath(root);
        if (!fullCache.Equals(fullRoot, StringComparison.OrdinalIgnoreCase) &&
            fullCache.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            var builder = new RequestContextBuilder().WithCachePath(fullCache);
            if (!string.IsNullOrWhiteSpace(options?.AdditionalBrowserArguments))
            {
                var proxyArg = options.AdditionalBrowserArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(arg => arg.StartsWith("--proxy-server=", StringComparison.OrdinalIgnoreCase));
                if (proxyArg != null)
                {
                    string proxy = proxyArg.Substring("--proxy-server=".Length).Trim('"');
                    if (!string.IsNullOrWhiteSpace(proxy)) builder = builder.WithProxyServer(proxy);
                }
            }
            context = builder.Create();
        }
        return Task.FromResult(new CoreWebView2Environment(cache, options, context));
    }

    /// <summary>个人资料 JSON 损坏时备份并重建，避免 Chromium 弹出“发生个人资料错误”。</summary>
    private static void RepairCorruptProfileJson(string userDataDir)
    {
        foreach (var rel in new[] { "Local State", Path.Combine("Default", "Preferences"), Path.Combine("Default", "Secure Preferences") })
        {
            string path = Path.Combine(userDataDir, rel);
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            }
            catch
            {
                try { File.Move(path, path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss")); }
                catch { }
            }
        }
    }

    public CoreWebView2ContextMenuItem CreateContextMenuItem(string name, object icon, CoreWebView2ContextMenuItemKind kind) =>
        new() { Name = name, Label = name, Kind = kind };
}
