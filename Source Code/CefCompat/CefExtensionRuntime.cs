// CEF 扩展运行时：MV2/MV3 后台上下文、跨上下文消息总线、共享存储、DNR/webRequest 规则与定时器。
using CefSharp;
using CefSharp.Handler;
using CefSharp.WinForms;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Chaoguang.Desktop.Cef;

public sealed class CefExtensionRuntime
{
    private static readonly object Sync = new();
    private static readonly HashSet<IWebBrowser> Browsers = new();
    private static readonly Dictionary<string, Dictionary<string, string>> Storage = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<string>> DynamicDnrRules = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<(string UrlPattern, List<string> Types)>> WebRequestBlocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<string, System.Threading.Timer>> Alarms = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CefExtensionBackgroundHost> Backgrounds = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<CefExtensionContextMenuItem>> ContextMenus = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CefExtensionActionState> ActionStates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> EnabledRulesets = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<WebRequestHook>> WebRequestHooks = new(StringComparer.OrdinalIgnoreCase);
    // 记录用户在扩展详情页主动撤销的权限；未撤销时按 manifest 声明默认授予。
    private static readonly Dictionary<string, HashSet<string>> RevokedPermissions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> OptionalPermissions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<string>> SessionDnrRules = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<int, (string ExtId, string ItemId)> ContextMenuCommands = new();
    private static string storageDir;

    public sealed class CefExtensionContextMenuItem
    {
        public string ExtId { get; set; } = "";
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string ParentId { get; set; } = "";
        public string Contexts { get; set; } = "page";
        public string Type { get; set; } = "normal";
        public bool Enabled { get; set; } = true;
        public bool Visible { get; set; } = true;
    }

    public sealed class CefExtensionActionState
    {
        public string BadgeText { get; set; } = "";
        public string BadgeColor { get; set; } = "#E81123";
        public string Title { get; set; } = "";
        public string IconPath { get; set; } = "";
    }

    public sealed class CefExtensionNotification
    {
        public string ExtId { get; set; } = "";
        public string Id { get; set; } = "";
        public string Title { get; set; } = "";
        public string Message { get; set; } = "";
        public string IconUrl { get; set; } = "";
    }

    public sealed class WebRequestHook
    {
        public string ExtId { get; set; } = "";
        public string Stage { get; set; } = "onBeforeRequest";
        public string UrlPattern { get; set; } = "";
        public List<string> Types { get; } = new();
        public bool Blocking { get; set; }
        public List<(string Name, string Value)> ResponseHeaders { get; } = new();
    }

    public sealed class CefExtensionDnrDecision
    {
        public bool Block { get; set; }
        public string RedirectUrl { get; set; }
        public bool UpgradeScheme { get; set; }
        public string MatchedRuleId { get; set; }
        public List<(string Name, string Value, string Operation)> RequestHeaderMods { get; } = new();
    }

    public static event Action<string> ActionStateChanged;
    public static event Action<CefExtensionNotification> NotificationRequested;
    public static event Action<string, string> NotificationCleared;
    public static event Action<string> OpenOptionsPageRequested;

    public static CefExtensionActionState GetActionState(string id) =>
        ActionStates.TryGetValue(id ?? "", out var state) ? state : null;

    public static IReadOnlyList<CefExtensionContextMenuItem> GetContextMenuItems()
    {
        lock (Sync)
        {
            var result = new List<CefExtensionContextMenuItem>();
            foreach (var ext in CefExtensionEngine.Extensions)
            {
                if (!ext.Enabled || !ContextMenus.TryGetValue(ext.Id, out var items)) continue;
                result.AddRange(items.Where(i => i.Enabled && i.Visible));
            }
            return result;
        }
    }

    public static bool IsPermissionGranted(string extId, string permission)
    {
        var ext = CefExtensionEngine.Find(extId);
        if (ext == null || !ext.Enabled) return false;
        lock (Sync)
        {
            if (RevokedPermissions.TryGetValue(extId, out var revoked) && revoked.Contains(permission)) return false;
        }
        if (ext.Permissions.Contains(permission, StringComparer.OrdinalIgnoreCase) ||
            ext.HostPermissions.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        // MV3 的 declarativeNetRequestWithHostAccess 同样授予 declarativeNetRequest API。
        if (permission == "declarativeNetRequest")
        {
            lock (Sync)
                if (RevokedPermissions.TryGetValue(extId, out var revokedDnr) &&
                    revokedDnr.Contains("declarativeNetRequestWithHostAccess")) return false;
            if (ext.Permissions.Contains("declarativeNetRequestWithHostAccess", StringComparer.OrdinalIgnoreCase) ||
                ext.HostPermissions.Contains("declarativeNetRequestWithHostAccess", StringComparer.OrdinalIgnoreCase)) return true;
        }
        lock (Sync)
            if (OptionalPermissions.TryGetValue(extId, out var optional) && optional.Contains(permission)) return true;
        return permission == "storage" || permission == "alarms" || permission == "i18n" || permission == "activeTab";
    }

    public sealed class CefExtensionPermissionRequest
    {
        public string ExtId { get; set; } = "";
        public string ExtensionName { get; set; } = "";
        public List<string> Permissions { get; } = new();
    }

    /// <summary>扩展通过 chrome.permissions.request 请求未授予权限时由宿主弹窗确认。</summary>
    public static event Action<CefExtensionPermissionRequest, Action<bool>> PermissionRequestRequested;

    public static void SetPermissionGranted(string extId, string permission, bool granted)
    {
        bool changed = false;
        lock (Sync)
        {
            if (!RevokedPermissions.TryGetValue(extId, out var set)) RevokedPermissions[extId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            changed = granted ? set.Remove(permission) : set.Add(permission);
            if (!granted && OptionalPermissions.TryGetValue(extId, out var opt)) changed |= opt.Remove(permission);
        }
        if (changed) SavePermissions();
    }

    private static void LoadPermissions()
    {
        try
        {
            string path = Path.Combine(StorageDir, "extension-permissions.json");
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            lock (Sync)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.Array)
                        RevokedPermissions[p.Name] = p.Value.EnumerateArray()
                            .Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                string optPath = Path.Combine(StorageDir, "extension-optional-permissions.json");
                if (File.Exists(optPath))
                {
                    using var optDoc = JsonDocument.Parse(File.ReadAllText(optPath, Encoding.UTF8));
                    foreach (var p in optDoc.RootElement.EnumerateObject())
                        if (p.Value.ValueKind == JsonValueKind.Array)
                            OptionalPermissions[p.Name] = p.Value.EnumerateArray()
                                .Where(x => x.ValueKind == JsonValueKind.String)
                                .Select(x => x.GetString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
            }
        }
        catch { }
    }

    private static void SavePermissions()
    {
        try
        {
            Directory.CreateDirectory(StorageDir);
            Dictionary<string, HashSet<string>> snapshot;
            Dictionary<string, HashSet<string>> optionalSnapshot;
            lock (Sync)
            {
                snapshot = RevokedPermissions.ToDictionary(k => k.Key, k => k.Value.ToHashSet());
                optionalSnapshot = OptionalPermissions.ToDictionary(k => k.Key, k => k.Value.ToHashSet());
            }
            File.WriteAllText(Path.Combine(StorageDir, "extension-permissions.json"), JsonSerializer.Serialize(snapshot), Encoding.UTF8);
            File.WriteAllText(Path.Combine(StorageDir, "extension-optional-permissions.json"), JsonSerializer.Serialize(optionalSnapshot), Encoding.UTF8);
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "保存扩展权限失败：" + ex.Message); }
    }

    private static string StorageDir => storageDir ??= Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "ChaoguangHighSpeedBrowser", "extension-storage");

    public static void RegisterBrowser(IWebBrowser browser) { if (browser != null) lock (Sync) Browsers.Add(browser); }
    public static void UnregisterBrowser(IWebBrowser browser) { if (browser != null) lock (Sync) Browsers.Remove(browser); }

    public static void StartBackgrounds()
    {
        LoadPermissions();
        foreach (var ext in CefExtensionEngine.Extensions)
            if (ext.Enabled && ext.HasBackground) EnsureBackground(ext);
        // 19 万条 DNR 规则只在后台线程编译，IO 线程永远不等待，避免首屏请求被阻塞数十秒。
        QueueWarmUpRules();
    }

    public static void StopBackgrounds()
    {
        Interlocked.Exchange(ref warmUpDone, 0);
        lock (Sync)
        {
            foreach (var host in Backgrounds.Values) { try { host.Dispose(); } catch { } }
            Backgrounds.Clear();
            foreach (var timers in Alarms.Values) foreach (var timer in timers.Values) timer.Dispose();
            Alarms.Clear();
        }
    }

    public static void SyncBackground(CefExtensionInfo ext)
    {
        if (ext == null) return;
        if (!ext.Enabled || !ext.HasBackground) StopBackground(ext.Id);
        else EnsureBackground(ext);
    }

    private static void EnsureBackground(CefExtensionInfo ext)
    {
        CefExtensionBackgroundHost host = null;
        lock (Sync)
        {
            if (Backgrounds.ContainsKey(ext.Id)) return;
            try
            {
                host = new CefExtensionBackgroundHost(ext);
                Backgrounds[ext.Id] = host;
            }
            catch (Exception ex) { AppLog.Write("CEF-EXT", "创建后台上下文失败：" + ex.Message); return; }
        }
        // 创建 WinForms 后台窗体可能耗时，必须在 Sync 锁外执行，避免阻塞 CEF IO 线程上的请求判定。
        try
        {
            host.Start();
            AppLog.Write("CEF-EXT", "已启动后台上下文 " + ext.Name + "（MV" + ext.ManifestVersion + "）");
        }
        catch (Exception ex)
        {
            lock (Sync) Backgrounds.Remove(ext.Id);
            AppLog.Write("CEF-EXT", "启动后台上下文失败：" + ex.Message);
        }
    }

    internal static void StopBackground(string id)
    {
        lock (Sync)
        {
            if (Backgrounds.Remove(id, out var host)) { try { host.Dispose(); } catch { } }
        }
    }

    private static Dictionary<string, string> LoadStorage(string extId, string area)
    {
        string key = extId + "|" + area;
        lock (Sync)
        {
            if (Storage.TryGetValue(key, out var existing)) return existing;
        }
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            string path = Path.Combine(StorageDir, extId + "_" + area + ".json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                foreach (var p in doc.RootElement.EnumerateObject())
                    data[p.Name] = p.Value.GetRawText();
            }
        }
        catch { }
        lock (Sync) Storage[key] = data;
        return data;
    }

    private static void SaveStorage(string extId, string area, Dictionary<string, string> data)
    {
        try
        {
            Directory.CreateDirectory(StorageDir);
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var kv in data)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':').Append(kv.Value);
            }
            sb.Append('}');
            File.WriteAllText(Path.Combine(StorageDir, extId + "_" + area + ".json"), sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "保存扩展存储失败：" + ex.Message); }
    }

    // 主通道：window.CefSharp.PostMessage(JS→C#) + window.postMessage(C#→JS，广播到该 frame 的所有 JS World)。
    // 回退通道：不支持 CefSharp.PostMessage 时经同源 __cg_msg POST 上报，回包写入按上下文隔离的 Outbox。
    [ThreadStatic] private static string currentReplyTarget;
    [ThreadStatic] private static string currentContext;
    // 端口消息路由：portKey -> (发起端 ctx, 接收端 ctx)，避免回环广播导致无限回声。
    private static readonly Dictionary<string, (string Initiator, string Target)> PortRoutes = new(StringComparer.OrdinalIgnoreCase);

    private static string OutboxKey(string extId, string ctx) => (extId ?? "") + "|" + (ctx ?? "");

    private static void EnqueueTo(string key, string json)
    {
        lock (Sync)
        {
            if (!Outbox.TryGetValue(key, out var list)) Outbox[key] = list = new List<string>();
            if (list.Count > 512) list.RemoveRange(0, list.Count - 512);
            list.Add(json);
        }
    }

    private static void Enqueue(string extId, object payload)
    {
        if (string.IsNullOrEmpty(extId)) return;
        string json = JsonSerializer.Serialize(payload);
        string key = currentReplyTarget ?? OutboxKey(extId, "");
        EnqueueTo(key, json);
    }

    private static readonly Dictionary<string, string> ContextModes = new(StringComparer.Ordinal);

    /// <summary>向该扩展所有已注册的 JS 上下文广播事件（存储变更、消息、端口、定时器等）。</summary>
    public static void Broadcast(string extId, object payload, IWebBrowser exclude = null, string excludeCtx = null,
        Func<string, string, bool> contextFilter = null)
    {
        if (string.IsNullOrEmpty(extId)) return;
        string skip = excludeCtx ?? currentContext;
        string json = JsonSerializer.Serialize(payload);
        HashSet<string> contexts;
        lock (Sync)
            contexts = ActiveContexts.TryGetValue(extId, out var cs) ? new HashSet<string>(cs, StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        if (contexts.Count == 0)
        {
            if (string.IsNullOrEmpty(skip)) EnqueueTo(OutboxKey(extId, ""), json);
        }
        else foreach (var ctx in contexts)
        {
            if (string.Equals(ctx, skip, StringComparison.Ordinal)) continue;
            if (contextFilter != null)
            {
                string mode;
                lock (Sync) ContextModes.TryGetValue(ctx, out mode);
                if (!contextFilter(ctx, mode ?? "")) continue;
            }
            EnqueueTo(OutboxKey(extId, ctx), json);
        }
    }

    private static void SendToContext(string extId, string ctx, object payload)
    {
        if (string.IsNullOrEmpty(extId) || string.IsNullOrEmpty(ctx)) return;
        EnqueueTo(OutboxKey(extId, ctx), JsonSerializer.Serialize(payload));
    }

    private static void Reply(IWebBrowser source, IFrame frame, string extId, string seq, object data)
    {
        if (string.IsNullOrEmpty(seq)) return;
        Enqueue(extId, new { t = "ext-reply", extId, seq, data });
    }

    public static void RegisterContextMenuCommand(int commandId, string extId, string itemId)
    {
        lock (Sync) ContextMenuCommands[commandId] = (extId, itemId);
    }

    /// <summary>宿主右键菜单点击后回传给注册该菜单项的扩展。</summary>
    public static void FireContextMenuCommand(int commandId, string pageUrl, string selectionText)
    {
        (string ExtId, string ItemId) entry;
        lock (Sync) if (!ContextMenuCommands.TryGetValue(commandId, out entry)) return;
        FireContextMenuCommand(entry.ExtId, entry.ItemId, pageUrl, selectionText);
    }

    public static void FireContextMenuCommand(string extId, string itemId, string pageUrl, string selectionText)
    {
        var ext = CefExtensionEngine.Find(extId);
        if (ext == null || !ext.Enabled || !IsPermissionGranted(extId, "contextMenus")) return;
        CefExtensionContextMenuItem item = null;
        lock (Sync)
            if (ContextMenus.TryGetValue(extId, out var items))
                item = items.FirstOrDefault(x => x.Id == itemId);
        if (item == null) return;
        Broadcast(extId, new
        {
            t = "ext-contextmenu-click",
            extId,
            item = new { id = item.Id, title = item.Title, parentId = item.ParentId, contexts = item.Contexts },
            tab = new { id = 0, url = pageUrl ?? "" },
            onClickData = new { pageUrl = pageUrl ?? "", selectionText = selectionText ?? "" }
        });
    }

    /// <summary>工具栏扩展按钮点击（无 popup 时）触发 chrome.action.onClicked。</summary>
    public static void FireActionClicked(string extId, string tabUrl, string tabTitle)
    {
        AppLog.Write("CEF-EXT", "触发扩展工具栏点击 " + extId + " url=" + tabUrl);
        Broadcast(extId, new
        {
            t = "action-click", extId,
            tab = new { id = 0, url = tabUrl ?? "", title = tabTitle ?? "", active = true }
        });
    }

    public static void FireNotificationClicked(string extId, string notificationId) =>
        Broadcast(extId, new { t = "notification-click", extId, notificationId });

    private static readonly Dictionary<string, List<string>> Outbox = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> ActiveContexts = new(StringComparer.OrdinalIgnoreCase);

    private static string QueryValue(string url, string name)
    {
        int q = (url ?? "").IndexOf(name + "=", StringComparison.OrdinalIgnoreCase);
        if (q < 0) return "";
        string part = url.Substring(q + name.Length + 1).Split('&')[0];
        return Uri.UnescapeDataString(part);
    }

    public static string DrainOutbox(string extId, string ctx)
    {
        string key = OutboxKey(extId, ctx);
        List<string> batch;
        lock (Sync)
        {
            if (!Outbox.TryGetValue(key, out var list) || list.Count == 0) return "[]";
            batch = list.ToList();
            list.Clear();
        }
        return JsonSerializer.Serialize(batch);
    }

    /// <summary>
    /// 扩展桥统一入口：JS→C# 通过同源 __cg_msg POST 上报，C#→JS 回包写入该上下文的 Outbox 并随该请求响应返回。
    /// 同源 URL 避免跨源 CORS 与 DNS 解析，且不依赖 CEF 回调线程重入投递 JS。
    /// </summary>
    public static IResourceHandler HandleBridgeRequest(string url, IPostData postData, IWebBrowser webBrowser, IBrowser browser, IFrame frame)
    {
        try
        {
            string extId = QueryValue(url, "extId");
            string ctx = QueryValue(url, "ctx");
            if (!string.IsNullOrEmpty(extId) && !string.IsNullOrEmpty(ctx))
                lock (Sync)
                {
                    if (!ActiveContexts.TryGetValue(extId, out var set)) ActiveContexts[extId] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(ctx);
                    string ctxMode = QueryValue(url, "mode");
                    if (!string.IsNullOrEmpty(ctxMode)) lock (Sync) ContextModes[ctx] = ctxMode;
                }
            var body = new StringBuilder();
            if (postData?.Elements != null)
                foreach (var element in postData.Elements)
                    if (element?.Bytes != null) body.Append(Encoding.UTF8.GetString(element.Bytes));
            if (body.Length > 0)
            {
                foreach (var raw in body.ToString().Split('\n'))
                {
                    string json = raw.Trim();
                    if (json.Length == 0) continue;
                    HandleJsMessage(json, webBrowser, frame);
                }
            }
            string response = DrainOutbox(extId, ctx);
            byte[] bytes = Encoding.UTF8.GetBytes(response);
            var handler = new ResourceHandler("application/json", new MemoryStream(bytes), autoDisposeStream: true, "UTF-8")
            {
                StatusCode = 200, StatusText = "OK", ResponseLength = bytes.Length
            };
            handler.Headers["Access-Control-Allow-Origin"] = "*";
            handler.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
            handler.Headers["Access-Control-Allow-Headers"] = "*";
            handler.Headers["Cache-Control"] = "no-store";
            return handler;
        }
        catch (Exception ex)
        {
            AppLog.Write("CEF-EXT", "BRIDGE-ERR " + ex.Message);
            return null;
        }
    }

    private static readonly HttpClient FetchClient = new() { Timeout = TimeSpan.FromSeconds(12) };

    /// <summary>
    /// 扩展后台页运行在 loopback 虚拟 HTTP 源，不具备原生 chrome-extension:// 的跨源特权；
    /// 由宿主按 host_permissions 代为转发真实网络请求并补齐 CORS 头，确保 MV2/MV3 后台 fetch 可用。
    /// </summary>
    public static IResourceHandler HandleExtensionFetch(string extId, IRequest request)
    {
        try
        {
            var ext = CefExtensionEngine.Find(extId);
            string url = request?.Url ?? "";
            if (ext == null || !ext.Enabled || !CefExtensionEngine.MatchesHostPermission(ext, url)) return null;
            if (string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                var preflight = new ResourceHandler("text/plain", new MemoryStream(), autoDisposeStream: true)
                { StatusCode = 204, StatusText = "No Content", ResponseLength = 0 };
                preflight.Headers["Access-Control-Allow-Origin"] = "*";
                preflight.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                preflight.Headers["Access-Control-Allow-Headers"] = "*";
                preflight.Headers["Access-Control-Allow-Private-Network"] = "true";
                return preflight;
            }
            // 在 CEF IO 线程同步 HttpClient.SendAsync 会阻塞所有标签页的请求；
            // 改为异步 ResourceHandler，在后台任务完成网络请求后再 Continue 回调。
            string method = request.Method ?? "GET";
            var headers = request.Headers;
            string[][] headerCopy = headers != null
                ? headers.AllKeys.Where(k => !string.IsNullOrEmpty(k)).Select(k => new[] { k, headers[k] ?? "" }).ToArray()
                : Array.Empty<string[]>();
            var body = new MemoryStream();
            if (request.PostData?.Elements != null)
                foreach (var element in request.PostData.Elements)
                    if (element?.Bytes != null) body.Write(element.Bytes, 0, element.Bytes.Length);
            return new AsyncFetchResourceHandler(url, method, headerCopy, body.ToArray());
        }
        catch (Exception ex)
        {
            AppLog.Write("CEF-EXT", "后台 fetch 转发失败：" + ex.Message + " url=" + request?.Url);
            return null;
        }
    }

    private sealed class AsyncFetchResourceHandler : ResourceHandler
    {
        private readonly string url;
        private readonly string method;
        private readonly string[][] headers;
        private readonly byte[] postBody;

        public AsyncFetchResourceHandler(string url, string method, string[][] headers, byte[] postBody)
            : base("application/octet-stream", new MemoryStream(), autoDisposeStream: true, "UTF-8")
        {
            this.url = url;
            this.method = method;
            this.headers = headers;
            this.postBody = postBody;
        }

        public override CefReturnValue ProcessRequestAsync(IRequest request, ICallback callback)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    using var req = new HttpRequestMessage(new HttpMethod(method), url);
                    foreach (var kv in headers)
                    {
                        string key = kv[0];
                        if (key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                            key.Equals("Origin", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!string.IsNullOrEmpty(kv[1])) req.Headers.TryAddWithoutValidation(key, kv[1]);
                    }
                    if (postBody.Length > 0)
                    {
                        req.Content = new ByteArrayContent(postBody);
                        foreach (var kv in headers)
                            if (kv[0].StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
                                req.Content.Headers.TryAddWithoutValidation(kv[0], kv[1]);
                    }
                    using var resp = await FetchClient.SendAsync(req).ConfigureAwait(false);
                    byte[] bytes = resp.Content == null
                        ? Array.Empty<byte>()
                        : await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                    MimeType = resp.Content?.Headers?.ContentType?.MediaType ?? "application/octet-stream";
                    Charset = resp.Content?.Headers?.ContentType?.CharSet ?? "UTF-8";
                    StatusCode = (int)resp.StatusCode;
                    StatusText = resp.ReasonPhrase ?? "OK";
                    Stream = new MemoryStream(bytes);
                    ResponseLength = bytes.Length;
                    Headers["Access-Control-Allow-Origin"] = "*";
                    Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                    Headers["Access-Control-Allow-Headers"] = "*";
                    Headers["Access-Control-Allow-Private-Network"] = "true";
                    foreach (var h in resp.Headers)
                        if (h.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                            h.Key.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase))
                            Headers[h.Key] = string.Join(", ", h.Value);
                }
                catch (Exception ex)
                {
                    AppLog.Write("CEF-EXT", "后台 fetch 转发失败：" + ex.Message + " url=" + url);
                    MimeType = "text/plain";
                    StatusCode = 502;
                    StatusText = "Bad Gateway";
                    Stream = new MemoryStream(Array.Empty<byte>());
                    ResponseLength = 0;
                }
                finally
                {
                    try { callback.Continue(); } catch { }
                    try { callback.Dispose(); } catch { }
                }
            });
            return CefReturnValue.Continue;
        }
    }

    public static void HandleJsMessage(string json, IWebBrowser source, IFrame frame = null)
    {
        string previousTarget = currentReplyTarget;
        string previousContext = currentContext;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string id = GetStr(root, "extId") ?? "";
            string type = GetStr(root, "t") ?? "";
            string seq = GetStr(root, "seq") ?? "";
            string ctx = GetStr(root, "ctx") ?? "";
            currentReplyTarget = OutboxKey(id, ctx);
            currentContext = ctx;
            var ext = CefExtensionEngine.Find(id);
            if (ext == null || !ext.Enabled) return;

            // 按扩展详情页授权状态强制校验各 API 所需权限；撤销后立即生效。
            string requiredPermission = type switch
            {
                "ext-tabs" => "tabs",
                "ext-notification" => "notifications",
                "ext-contextmenu" => "contextMenus",
                "ext-webrequest" => "webRequest",
                "ext-script" => "scripting",
                "ext-dnr" => "declarativeNetRequest",
                "ext-history" => "history",
                "ext-browsingData" => "browsingData",
                "ext-cookies" => "cookies",
                "ext-downloads" => "downloads",
                "ext-topSites" => "topSites",
                "ext-search" => "search",
                _ => null
            };
            if (requiredPermission != null && !IsPermissionGranted(id, requiredPermission))
            {
                Reply(source, frame, id, seq, new { error = "权限已被撤销：" + requiredPermission });
                return;
            }

            switch (type)
            {
                case "ext-storage":
                {
                    string area = GetStr(root, "area") ?? "local";
                    string op = GetStr(root, "op") ?? "get";
                    var data = LoadStorage(id, area);
                    object result = null;
                    if (op == "get")
                    {
                        var keys = root.TryGetProperty("payload", out var p) ? p : default;
                        var output = new Dictionary<string, object>();
                        if (keys.ValueKind == JsonValueKind.String && keys.GetString() is string single && data.ContainsKey(single))
                            output[single] = JsonDocument.Parse(data[single]).RootElement.Clone();
                        else if (keys.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var k in keys.EnumerateArray())
                                if (k.ValueKind == JsonValueKind.String && data.TryGetValue(k.GetString(), out var v))
                                    output[k.GetString()] = JsonDocument.Parse(v).RootElement.Clone();
                        }
                        else if (keys.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var p2 in keys.EnumerateObject())
                                output[p2.Name] = data.TryGetValue(p2.Name, out var v2) ? JsonDocument.Parse(v2).RootElement.Clone() : p2.Value.Clone();
                        }
                        else
                        {
                            foreach (var kv in data) output[kv.Key] = JsonDocument.Parse(kv.Value).RootElement.Clone();
                        }
                        result = output;
                    }
                    else if (op == "getBytesInUse")
                    {
                        var keys = root.TryGetProperty("payload", out var bk) ? bk : default;
                        long bytes = 0;
                        if (keys.ValueKind == JsonValueKind.String && data.TryGetValue(keys.GetString(), out var one))
                            bytes = Encoding.UTF8.GetByteCount(keys.GetString()) + Encoding.UTF8.GetByteCount(one);
                        else if (keys.ValueKind == JsonValueKind.Array)
                            foreach (var k in keys.EnumerateArray())
                                if (k.ValueKind == JsonValueKind.String && data.TryGetValue(k.GetString(), out var v))
                                    bytes += Encoding.UTF8.GetByteCount(k.GetString()) + Encoding.UTF8.GetByteCount(v);
                        else
                            foreach (var kv in data) bytes += Encoding.UTF8.GetByteCount(kv.Key) + Encoding.UTF8.GetByteCount(kv.Value);
                        result = bytes;
                    }
                    else if (op == "set" && root.TryGetProperty("payload", out var items) && items.ValueKind == JsonValueKind.Object)
                    {
                        var changes = new Dictionary<string, object>();
                        foreach (var p in items.EnumerateObject())
                        {
                            data.TryGetValue(p.Name, out var old);
                            data[p.Name] = p.Value.GetRawText();
                            changes[p.Name] = new { oldValue = old == null ? (object)null : JsonDocument.Parse(old).RootElement.Clone(), newValue = p.Value.Clone() };
                        }
                        SaveStorage(id, area, data);
                        if (changes.Count > 0) Broadcast(id, new { t = "ext-storage-changed", extId = id, area, changes });
                        result = new { };
                    }
                    else if (op == "remove" && root.TryGetProperty("payload", out var rem))
                    {
                        IEnumerable<JsonElement> rems = rem.ValueKind == JsonValueKind.Array ? rem.EnumerateArray().ToList() : new List<JsonElement> { rem };
                        var changes = new Dictionary<string, object>();
                        foreach (var k in rems)
                            if (k.ValueKind == JsonValueKind.String && data.Remove(k.GetString(), out var old))
                                changes[k.GetString()] = new { oldValue = JsonDocument.Parse(old).RootElement.Clone() };
                        SaveStorage(id, area, data);
                        if (changes.Count > 0) Broadcast(id, new { t = "ext-storage-changed", extId = id, area, changes });
                        result = new { };
                    }
                    else if (op == "clear")
                    {
                        var changes = new Dictionary<string, object>();
                        foreach (var kv in data)
                            changes[kv.Key] = new { oldValue = JsonDocument.Parse(kv.Value).RootElement.Clone() };
                        data.Clear(); SaveStorage(id, area, data);
                        if (changes.Count > 0) Broadcast(id, new { t = "ext-storage-changed", extId = id, area, changes });
                        result = new { };
                    }
                    Reply(source, frame, id, seq, result);
                    break;
                }
                case "ext-msg":
                {
                    string fromSeq = seq;
                    string msgRaw = root.TryGetProperty("msg", out var m) ? m.GetRawText() : "";
                    object msgValue = string.IsNullOrEmpty(msgRaw) ? null : JsonSerializer.Deserialize<object>(msgRaw);
                    if (msgRaw.IndexOf("deck-visibility-request", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        msgRaw.IndexOf("settings-read", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        msgRaw.IndexOf("page-theme-read", StringComparison.OrdinalIgnoreCase) >= 0)
                        AppLog.Write("CEF-EXT", "MSG " + GetStr(root, "sender") + " " + msgRaw.Substring(0, Math.Min(300, msgRaw.Length)));
                    // Chrome 的 runtime.sendMessage 只在内容脚本与后台之间投递，不会广播给同页面的其它内容脚本；
                    // 若把消息投给内容脚本，它们会以 null 抢占回复，导致扩展设置读取失败与卡牌不显示。
                    string senderMode = GetStr(root, "mode") ?? "";
                    Func<string, string, bool> msgFilter = string.Equals(senderMode, "background", StringComparison.Ordinal)
                        ? (ctx, m) => !string.Equals(m, "background", StringComparison.Ordinal)
                        : (ctx, m) => string.Equals(m, "background", StringComparison.Ordinal);
                    Broadcast(id, new
                    {
                        t = "ext-msg", extId = id, mode = senderMode,
                        sender = GetStr(root, "sender"), fromExtId = id,
                        msg = msgValue,
                        frameUrl = source?.GetBrowser()?.MainFrame?.Url ?? "",
                        tab = new { id = GetInt(root, "tabId"), url = source?.GetBrowser()?.MainFrame?.Url ?? "" },
                        needReply = root.TryGetProperty("needReply", out var nr) && nr.ValueKind == JsonValueKind.True,
                        fromSeq
                    }, exclude: source, contextFilter: msgFilter);
                    break;
                }
                case "ext-msg-reply":
                {
                    string to = GetStr(root, "to") ?? "";
                    string replyRaw = root.TryGetProperty("data", out var d) ? d.GetRawText() : "";
                    object replyValue = string.IsNullOrEmpty(replyRaw) ? null : JsonSerializer.Deserialize<object>(replyRaw);
                    if (!string.IsNullOrEmpty(to))
                        AppLog.Write("CEF-EXT", "REPLY to=" + to + " sender=" + GetStr(root, "sender") + " data=" + replyRaw.Substring(0, Math.Min(200, replyRaw.Length)));
                    Broadcast(id, new { t = "ext-msg-reply", extId = id, sender = GetStr(root, "sender"), to, data = replyValue }, exclude: source);
                    break;
                }
                case "ext-tabs":
                {
                    string op = GetStr(root, "op") ?? "query";
                    int tabId = GetInt(root, "tabId");
                    if (op == "query" || op == "get" || op == "getCurrent")
                    {
                        var tabs = MainWindow.Current?.GetCefTabInfos() ?? Array.Empty<object>();
                        if (op == "query")
                        {
                            Reply(source, frame, id, seq, tabs);
                        }
                        else
                        {
                            object found = null;
                            if (op == "getCurrent")
                            {
                                string frameUrl = source?.GetBrowser()?.MainFrame?.Url ?? "";
                                found = tabs.FirstOrDefault(t => t is Dictionary<string, object> d &&
                                    string.Equals(d.TryGetValue("url", out var u) ? u as string : "", frameUrl, StringComparison.OrdinalIgnoreCase));
                            }
                            else
                            {
                                foreach (var t in tabs)
                                    if (t is Dictionary<string, object> d && d.TryGetValue("id", out var v) && v is int i && i == tabId)
                                    { found = t; break; }
                            }
                            Reply(source, frame, id, seq, found ?? new { id = tabId, url = source?.GetBrowser()?.MainFrame?.Url ?? "" });
                        }
                    }
                    else if (op == "create")
                    {
                        string url = GetStr(root, "url");
                        MainWindow.Current?.OpenNewTabFromCef(url);
                        Reply(source, frame, id, seq, new { id = tabId, url });
                    }
                    else if (op == "update")
                    {
                        var props = root.TryGetProperty("props", out var pObj) && pObj.ValueKind == JsonValueKind.Object ? pObj : default;
                        string url = GetStr(props, "url");
                        bool? active = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("active", out var a) && a.ValueKind != JsonValueKind.Null ? a.GetBoolean() : null;
                        bool? pinned = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("pinned", out var pn) && pn.ValueKind != JsonValueKind.Null ? pn.GetBoolean() : null;
                        bool? muted = props.ValueKind == JsonValueKind.Object && props.TryGetProperty("muted", out var mu) && mu.ValueKind != JsonValueKind.Null ? mu.GetBoolean() : null;
                        MainWindow.Current?.UpdateCefTab(tabId, url, active, pinned, muted);
                        Reply(source, frame, id, seq, new { id = tabId, url });
                    }
                    else if (op == "remove")
                    {
                        MainWindow.Current?.RemoveCefTab(tabId);
                        Reply(source, frame, id, seq, new { });
                    }
                    else if (op == "reload")
                    {
                        MainWindow.Current?.ReloadCefTab(tabId);
                        Reply(source, frame, id, seq, new { });
                    }
                    else if (op == "captureVisibleTab")
                    {
                        MainWindow.Current?.CaptureCefTabPreview();
                        Reply(source, frame, id, seq, "");
                    }
                    break;
                }
                case "ext-dnr":
                {
                    string op = GetStr(root, "op") ?? "dynamic";
                    var target = op == "session" ? SessionDnrRules : DynamicDnrRules;
                    object result = new { };
                    string compileKey = null;
                    List<string> compileRaw = null;
                    lock (Sync)
                    {
                        if (!target.TryGetValue(id, out var list)) target[id] = list = new List<string>();
                        if (root.TryGetProperty("removeRuleIds", out var removals) && removals.ValueKind == JsonValueKind.Array)
                        {
                            var ids = removals.EnumerateArray().Select(x => x.ToString()).ToHashSet();
                            list.RemoveAll(r => { try { using var rd = JsonDocument.Parse(r); return ids.Contains(GetStr(rd.RootElement, "id") ?? ""); } catch { return false; } });
                        }
                        if (root.TryGetProperty("addRules", out var adds) && adds.ValueKind == JsonValueKind.Array)
                            foreach (var rule in adds.EnumerateArray()) list.Add(rule.GetRawText());
                        if (op == "rulesets")
                        {
                            if (!EnabledRulesets.TryGetValue(id, out var sets))
                                EnabledRulesets[id] = sets = new HashSet<string>(ext.EnabledStaticRulesets, StringComparer.OrdinalIgnoreCase);
                            if (root.TryGetProperty("enable", out var en) && en.ValueKind == JsonValueKind.Array)
                                foreach (var s in en.EnumerateArray()) if (s.ValueKind == JsonValueKind.String) sets.Add(s.GetString());
                            if (root.TryGetProperty("disable", out var dis) && dis.ValueKind == JsonValueKind.Array)
                                foreach (var s in dis.EnumerateArray()) if (s.ValueKind == JsonValueKind.String) sets.Remove(s.GetString());
                            QueueWarmUpRules();
                        }
                        else if (op == "dynamic" || op == "session")
                        {
                            string versionKey = id + ":" + (op == "session" ? "sess" : "dyn");
                            BumpDnrVersion(versionKey);
                            compileKey = versionKey + ":" + GetDnrVersion(versionKey);
                            compileRaw = list.ToList();
                        }
                        if (op == "getDynamic") result = list.ToList();
                        else if (op == "getSession") result = SessionDnrRules.TryGetValue(id, out var session) ? session.ToList() : new List<string>();
                        else if (op == "getRulesets") result = EnabledRulesets.TryGetValue(id, out var current) ? current.ToList() : new List<string>();
                    }
                    if (compileKey != null && compileRaw != null)
                    {
                        var key = compileKey;
                        var raw = compileRaw;
                        _ = Task.Run(() => GetCompiledRules(key, raw));
                    }
                    Reply(source, frame, id, seq, result);
                    break;
                }
                case "ext-webrequest":
                {
                    string op = GetStr(root, "op") ?? "block";
                    var types = new List<string>();
                    if (root.TryGetProperty("types", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
                        foreach (var t in tArr.EnumerateArray()) types.Add(t.GetString() ?? "");
                    lock (Sync)
                    {
                        if (op == "block" && root.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
                        {
                            if (!WebRequestBlocks.TryGetValue(id, out var list)) WebRequestBlocks[id] = list = new List<(string, List<string>)>();
                            foreach (var u in urls.EnumerateArray())
                                if (u.ValueKind == JsonValueKind.String) list.Add((u.GetString() ?? "", types));
                        }
                        else if (op == "register" && root.TryGetProperty("urls", out var urls2) && urls2.ValueKind == JsonValueKind.Array)
                        {
                            if (!WebRequestHooks.TryGetValue(id, out var hooks)) WebRequestHooks[id] = hooks = new List<WebRequestHook>();
                            string stage = GetStr(root, "stage") ?? "onBeforeRequest";
                            bool blocking = root.TryGetProperty("blocking", out var bl) && bl.ValueKind == JsonValueKind.True;
                            foreach (var u in urls2.EnumerateArray())
                                if (u.ValueKind == JsonValueKind.String)
                                {
                                    var hook = new WebRequestHook { ExtId = id, Stage = stage, UrlPattern = u.GetString() ?? "", Blocking = blocking };
                                    hook.Types.AddRange(types);
                                    hooks.Add(hook);
                                }
                        }
                        else if (op == "modifyHeaders" && root.TryGetProperty("headers", out var hdrs) && hdrs.ValueKind == JsonValueKind.Array)
                        {
                            if (!WebRequestHooks.TryGetValue(id, out var hooks)) WebRequestHooks[id] = hooks = new List<WebRequestHook>();
                            var hook = new WebRequestHook { ExtId = id, Stage = "onHeadersReceived", UrlPattern = GetStr(root, "url") ?? "*", Blocking = true };
                            foreach (var h in hdrs.EnumerateArray())
                                if (h.ValueKind == JsonValueKind.String && h.GetString() is string headerLine)
                                {
                                    int colon = headerLine.IndexOf(':');
                                    if (colon > 0) hook.ResponseHeaders.Add((headerLine.Substring(0, colon).Trim(), headerLine.Substring(colon + 1).Trim()));
                                }
                            hooks.Add(hook);
                        }
                    }
                    Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-alarm":
                {
                    string op = GetStr(root, "op") ?? "create";
                    lock (Sync)
                    {
                        if (!Alarms.TryGetValue(id, out var map)) Alarms[id] = map = new Dictionary<string, System.Threading.Timer>();
                        if (op == "clearAll") { foreach (var timer in map.Values) timer.Dispose(); map.Clear(); }
                        else
                        {
                            string name = GetStr(root, "name") ?? "";
                            if (map.TryGetValue(name, out var old)) old.Dispose();
                            if (op == "create")
                            {
                                double delay = root.TryGetProperty("delay", out var dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetDouble() : 0;
                                double period = root.TryGetProperty("period", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetDouble() : 0;
                                int due = Math.Max(1, (int)(delay * 60 * 1000));
                                int interval = period > 0 ? Math.Max(1, (int)(period * 60 * 1000)) : Timeout.Infinite;
                                map[name] = new System.Threading.Timer(_ =>
                                    Broadcast(id, new { t = "alarm", extId = id, name, scheduledTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }),
                                    null, due, interval);
                            }
                        }
                    }
                    Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-script":
                {
                    string op = GetStr(root, "op") ?? "execute";
                    var details = root.TryGetProperty("details", out var d2) ? d2 : default;
                    var main = MainWindow.Current?.ActiveCefView?.CoreWebView2;
                    if (main != null)
                    {
                        string argsJson = details.ValueKind == JsonValueKind.Object &&
                            details.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array
                            ? argsEl.GetRawText() : "[]";
                        string bridgeArg = "window.__cgExtBridges[" + JsonSerializer.Serialize(ext.Id) + "]";
                        string bridgeInit = "var __prev=window.chrome;window.chrome=" + bridgeArg + ";";
                        if (details.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                            foreach (var f in files.EnumerateArray())
                                if (f.ValueKind == JsonValueKind.String)
                                {
                                    string rel = f.GetString();
                                    string path = CefExtensionEngine.ResolveExtensionPath(ext, rel);
                                    string code = path != null ? CefExtensionEngine.ReadRewrittenExtensionText(ext, path, ext.Id) : null;
                                    if (!string.IsNullOrWhiteSpace(code))
                                        _ = main.ExecuteScriptAsync(op == "css"
                                            ? "var s=document.createElement('style');s.textContent=" + JsonSerializer.Serialize(code) + ";(document.head||document.documentElement).appendChild(s);"
                                            : "(function(){" + CefExtensionEngine.BuildChromeBridge(ext, background: false, assignWindowChrome: false) +
                                              bridgeInit + "try{" + code + "\n}finally{window.chrome=__prev;}})();");
                                }
                        if (details.TryGetProperty("func", out var fn) && fn.ValueKind == JsonValueKind.String)
                            _ = main.ExecuteScriptAsync("(function(){" +
                                CefExtensionEngine.BuildChromeBridge(ext, background: false, assignWindowChrome: false) +
                                bridgeInit + "try{return (" + fn.GetString() + ").apply(null," + argsJson + ");}finally{window.chrome=__prev;}})();");
                    }
                    Reply(source, frame, id, seq, new object[0]);
                    break;
                }
                case "ext-contextmenu":
                {
                    string op = GetStr(root, "op") ?? "create";
                    lock (Sync)
                    {
                        if (!ContextMenus.TryGetValue(id, out var items)) ContextMenus[id] = items = new List<CefExtensionContextMenuItem>();
                        if (op == "removeAll") items.Clear();
                        else if (op == "remove")
                        {
                            string itemId = GetStr(root, "id");
                            items.RemoveAll(x => x.Id == itemId);
                        }
                        else if (op == "create" && root.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object)
                        {
                            var item = new CefExtensionContextMenuItem
                            {
                                ExtId = id,
                                Id = GetStr(itemEl, "id") ?? ("mi" + items.Count),
                                Title = GetStr(itemEl, "title") ?? "",
                                ParentId = GetStr(itemEl, "parentId") ?? "",
                                Contexts = itemEl.TryGetProperty("contexts", out var ctxArr) && ctxArr.ValueKind == JsonValueKind.Array
                                    ? string.Join(",", ctxArr.EnumerateArray().Select(x => x.GetString())) : "page",
                                Type = GetStr(itemEl, "type") ?? "normal",
                                Enabled = !itemEl.TryGetProperty("enabled", out var en) || en.ValueKind != JsonValueKind.False,
                                Visible = !itemEl.TryGetProperty("visible", out var vis) || vis.ValueKind != JsonValueKind.False
                            };
                            items.RemoveAll(x => x.Id == item.Id);
                            items.Add(item);
                        }
                        else if (op == "update" && root.TryGetProperty("item", out var upd) && upd.ValueKind == JsonValueKind.Object)
                        {
                            string itemId = GetStr(root, "id");
                            var existing = items.FirstOrDefault(x => x.Id == itemId);
                            if (existing != null)
                            {
                                if (upd.TryGetProperty("title", out var ti)) existing.Title = ti.GetString() ?? existing.Title;
                                if (upd.TryGetProperty("enabled", out var en)) existing.Enabled = en.ValueKind != JsonValueKind.False;
                                if (upd.TryGetProperty("visible", out var vis)) existing.Visible = vis.ValueKind != JsonValueKind.False;
                            }
                        }
                    }
                    Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-action":
                {
                    CefExtensionActionState state;
                    lock (Sync)
                    {
                        if (!ActionStates.TryGetValue(id, out state)) ActionStates[id] = state = new CefExtensionActionState { Title = ext.Name };
                    }
                    string op = GetStr(root, "op") ?? "";
                    if (op == "setBadgeText") lock (Sync) state.BadgeText = GetStr(root, "text") ?? "";
                    else if (op == "setBadgeBackgroundColor") lock (Sync) state.BadgeColor = GetStr(root, "color") ?? "#E81123";
                    else if (op == "setTitle") lock (Sync) state.Title = GetStr(root, "title") ?? ext.Name;
                    else if (op == "setIcon") lock (Sync) state.IconPath = GetStr(root, "path") ?? "";
                    try { ActionStateChanged?.Invoke(id); } catch { }
                    Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-notification":
                {
                    string op = GetStr(root, "op") ?? "create";
                    string nid = GetStr(root, "id") ?? "";
                    if (op == "create")
                    {
                        try
                        {
                            NotificationRequested?.Invoke(new CefExtensionNotification
                            {
                                ExtId = id, Id = nid,
                                Title = GetStr(root, "title") ?? ext.Name,
                                Message = GetStr(root, "message") ?? "",
                                IconUrl = GetStr(root, "iconUrl") ?? ""
                            });
                        }
                        catch (Exception ex) { AppLog.Write("CEF-EXT", "显示扩展通知失败：" + ex.Message); }
                    }
                    else if (op == "clear")
                    {
                        try { NotificationCleared?.Invoke(id, nid); } catch { }
                    }
                    Reply(source, frame, id, seq, nid);
                    break;
                }
                case "ext-runtime-connect":
                {
                    string op = GetStr(root, "op") ?? "";
                    if (op == "openOptionsPage")
                    {
                        try { OpenOptionsPageRequested?.Invoke(id); } catch { }
                    }
                    else
                    {
                        string portId = GetStr(root, "portId") ?? "";
                        string portKey = id + "|" + portId;
                        string targetCtx = null;
                        lock (Sync)
                        {
                            if (ActiveContexts.TryGetValue(id, out var cs))
                                foreach (var c in cs)
                                    if (!string.Equals(c, currentContext, StringComparison.Ordinal)) { targetCtx = c; break; }
                            PortRoutes[portKey] = (currentContext, targetCtx);
                        }
                        object connectPayload = new
                        {
                            t = "ext-port-connect", extId = id, portId,
                            name = GetStr(root, "name") ?? "",
                            tab = new { id = GetInt(root, "tabId"), url = source?.GetBrowser()?.MainFrame?.Url ?? "" }
                        };
                        if (!string.IsNullOrEmpty(targetCtx)) SendToContext(id, targetCtx, connectPayload);
                        else Broadcast(id, connectPayload);
                    }
                    Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-port-message":
                {
                    string portId = GetStr(root, "portId") ?? "";
                    string portKey = id + "|" + portId;
                    object msgPayload = new
                    {
                        t = "ext-port-message", extId = id, portId,
                        msg = root.TryGetProperty("msg", out var pm) ? JsonSerializer.Deserialize<object>(pm.GetRawText()) : null
                    };
                    string targetCtx = null;
                    lock (Sync) if (PortRoutes.TryGetValue(portKey, out var route))
                        targetCtx = string.Equals(currentContext, route.Initiator, StringComparison.Ordinal) ? route.Target :
                            (string.Equals(currentContext, route.Target, StringComparison.Ordinal) ? route.Initiator : null);
                    if (!string.IsNullOrEmpty(targetCtx)) SendToContext(id, targetCtx, msgPayload);
                    else Broadcast(id, msgPayload);
                    break;
                }
                case "ext-port-disconnect":
                {
                    string portId = GetStr(root, "portId") ?? "";
                    lock (Sync) PortRoutes.Remove(id + "|" + portId);
                    Broadcast(id, new { t = "ext-port-disconnect", extId = id, portId });
                    break;
                }
                case "ext-history":
                {
                    string op = GetStr(root, "op") ?? "search";
                    var payload = root.TryGetProperty("payload", out var hp) ? hp : default;
                    object result = null;
                    if (op == "search")
                    {
                        string text = GetStr(payload, "text") ?? "";
                        int max = GetInt(payload, "maxResults");
                        result = MainWindow.Current?.GetExtensionHistoryItems(text, max < 0 ? 100 : max) ?? Array.Empty<object>();
                    }
                    else if (op == "deleteUrl")
                    {
                        string url = GetStr(payload, "url");
                        if (!string.IsNullOrEmpty(url))
                        {
                            MainWindow.Current?.DeleteExtensionHistoryItem(url);
                            Broadcast(id, new { t = "ext-history-deleted", extId = id, url });
                        }
                    }
                    else if (op == "deleteRange")
                    {
                        DateTime? start = TimeMs(payload, "startTime") ?? TimeMs(payload, "since");
                        DateTime? end = TimeMs(payload, "endTime") ?? TimeMs(payload, "until");
                        MainWindow.Current?.DeleteExtensionHistoryItem(null, start, end);
                    }
                    else if (op == "deleteAll")
                    {
                        MainWindow.Current?.ClearExtensionHistoryItems();
                    }
                    else if (op == "getVisits")
                    {
                        string url = GetStr(payload, "url");
                        var items = MainWindow.Current?.GetExtensionHistoryItems(url, 100) ?? Array.Empty<object>();
                        result = items.Length > 0 ? items : Array.Empty<object>();
                    }
                    Reply(source, frame, id, seq, result);
                    break;
                }
                case "ext-topSites":
                {
                    Reply(source, frame, id, seq, MainWindow.Current?.GetExtensionTopSites() ?? Array.Empty<object>());
                    break;
                }
                case "ext-search":
                {
                    var payload = root.TryGetProperty("payload", out var sp) ? sp : default;
                    MainWindow.Current?.OpenExtensionSearch(GetStr(payload, "text"), GetStr(payload, "disposition"));
                    Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-browsingData":
                {
                    string optionsJson = root.TryGetProperty("options", out var bo) ? bo.GetRawText() : "{}";
                    string typesJson = root.TryGetProperty("dataTypes", out var bt) ? bt.GetRawText() : "{}";
                    string replyKey = currentReplyTarget ?? OutboxKey(id, "");
                    _ = Task.Run(async () =>
                    {
                        try { await MainWindow.Current.ClearExtensionBrowsingDataAsync(optionsJson, typesJson); }
                        catch (Exception ex) { AppLog.Write("CEF-EXT", "清理浏览数据异常：" + ex.Message); }
                        EnqueueTo(replyKey, JsonSerializer.Serialize(new { t = "ext-reply", extId = id, seq, data = (object)null }));
                    });
                    break;
                }
                case "ext-cookies":
                {
                    string op = GetStr(root, "op") ?? "getAll";
                    var payload = root.TryGetProperty("payload", out var cp) ? cp : default;
                    string url = GetStr(payload, "url");
                    string name = GetStr(payload, "name");
                    string replyKey = currentReplyTarget ?? OutboxKey(id, "");
                    if (op == "get" || op == "getAll")
                    {
                        var cookies = MainWindow.Current?.GetExtensionCookies(url, name) ?? Array.Empty<object>();
                        Reply(source, frame, id, seq, op == "get" ? (cookies.Length > 0 ? cookies[0] : null) : cookies);
                    }
                    else if (op == "remove" || op == "removeAll")
                    {
                        _ = Task.Run(async () =>
                        {
                            try { await MainWindow.Current.DeleteExtensionCookiesAsync(url, name); }
                            catch (Exception ex) { AppLog.Write("CEF-EXT", "删除 Cookie 异常：" + ex.Message); }
                            Broadcast(id, new { t = "ext-cookies-changed", extId = id, url = url ?? "", name = name ?? "", removed = true });
                            EnqueueTo(replyKey, JsonSerializer.Serialize(new { t = "ext-reply", extId = id, seq, data = (object)null }));
                        });
                    }
                    else if (op == "set")
                    {
                        var details = new Dictionary<string, object>();
                        if (payload.ValueKind == JsonValueKind.Object)
                            foreach (var p in payload.EnumerateObject())
                                details[p.Name] = p.Value.ValueKind switch
                                {
                                    JsonValueKind.String => p.Value.GetString(),
                                    JsonValueKind.True => true,
                                    JsonValueKind.False => false,
                                    JsonValueKind.Number => p.Value.TryGetDouble(out var d) ? d : 0.0,
                                    _ => null
                                };
                        _ = Task.Run(async () =>
                        {
                            bool ok = false;
                            try { ok = await MainWindow.Current.SetExtensionCookieAsync(details); }
                            catch (Exception ex) { AppLog.Write("CEF-EXT", "设置 Cookie 异常：" + ex.Message); }
                            EnqueueTo(replyKey, JsonSerializer.Serialize(new { t = "ext-reply", extId = id, seq, data = ok ? details : (object)null }));
                        });
                    }
                    else Reply(source, frame, id, seq, new { });
                    break;
                }
                case "ext-downloads":
                {
                    string op = GetStr(root, "op") ?? "search";
                    var payload = root.TryGetProperty("payload", out var dp) ? dp : default;
                    object result = null;
                    if (op == "search")
                    {
                        string query = GetStr(payload, "query");
                        int max = GetInt(payload, "maxResults");
                        result = DownloadManager.GetHistoryItems(query, max < 0 ? 100 : max);
                    }
                    else if (op == "erase")
                    {
                        MainWindow.Current?.DispatcherQueue.TryEnqueue(() => DownloadManager.ClearHistory());
                        result = true;
                    }
                    Reply(source, frame, id, seq, result);
                    break;
                }
                case "ext-permissions":
                {
                    string op = GetStr(root, "op") ?? "contains";
                    var requested = new List<string>();
                    foreach (string key in new[] { "permissions", "origins" })
                        if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                            foreach (var p in arr.EnumerateArray()) if (p.ValueKind == JsonValueKind.String) requested.Add(p.GetString());
                    object result;
                    if (op == "getAll")
                    {
                        var granted = new Dictionary<string, bool>();
                        foreach (var p in ext.Permissions) granted[p] = IsPermissionGranted(id, p);
                        foreach (var p in ext.HostPermissions) granted[p] = IsPermissionGranted(id, p);
                        lock (Sync)
                            if (OptionalPermissions.TryGetValue(id, out var opt))
                                foreach (var p in opt) granted[p] = IsPermissionGranted(id, p);
                        result = granted;
                    }
                    else if (op == "request")
                    {
                        var missing = new List<string>();
                        bool revoked = false;
                        foreach (var p in requested)
                        {
                            if (IsPermissionGranted(id, p)) continue;
                            lock (Sync)
                                if (RevokedPermissions.TryGetValue(id, out var set) && set.Contains(p)) revoked = true;
                            if (!revoked) missing.Add(p);
                        }
                        if (missing.Count > 0 && PermissionRequestRequested != null)
                        {
                            var req = new CefExtensionPermissionRequest { ExtId = id, ExtensionName = ext.Name };
                            req.Permissions.AddRange(missing);
                            bool replied = false;
                            void Finish(bool allow)
                            {
                                if (replied) return;
                                replied = true;
                                if (allow)
                                {
                                    foreach (var p in missing)
                                    {
                                        lock (Sync)
                                        {
                                            if (!OptionalPermissions.TryGetValue(id, out var opt)) OptionalPermissions[id] = opt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                            opt.Add(p);
                                        }
                                        SetPermissionGranted(id, p, true);
                                    }
                                }
                                bool ok = !revoked && requested.All(p => IsPermissionGranted(id, p));
                                Reply(source, frame, id, seq, ok);
                            }
                            try { PermissionRequestRequested(req, Finish); }
                            catch { Finish(false); }
                            return;
                        }
                        bool all = !revoked;
                        foreach (var p in requested)
                        {
                            if (IsPermissionGranted(id, p)) continue;
                            bool wasRevoked;
                            lock (Sync) wasRevoked = RevokedPermissions.TryGetValue(id, out var set) && set.Contains(p);
                            if (wasRevoked) { all = false; continue; }
                            lock (Sync)
                            {
                                if (!OptionalPermissions.TryGetValue(id, out var opt)) OptionalPermissions[id] = opt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                opt.Add(p);
                            }
                            SetPermissionGranted(id, p, true);
                        }
                        result = all;
                    }
                    else if (op == "remove")
                    {
                        foreach (var p in requested) SetPermissionGranted(id, p, false);
                        result = true;
                    }
                    else
                    {
                        bool all = requested.Count > 0;
                        foreach (var p in requested) if (!IsPermissionGranted(id, p)) { all = false; break; }
                        result = all;
                    }
                    Reply(source, frame, id, seq, result);
                    break;
                }
            }
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "处理扩展消息失败：" + ex.Message); }
        finally { currentReplyTarget = previousTarget; currentContext = previousContext; }
    }

    /// <summary>按 MV3 declarativeNetRequest 与 MV2 webRequest 规则判定是否拦截或重定向请求。</summary>
    private sealed class CompiledDnrRule
    {
        public int Priority;
        public string RuleId;
        public bool Allow;
        public bool Block;
        public bool UpgradeScheme;
        public string RedirectUrl;
        public string RedirectSubstitution;
        public List<(string Name, string Value, string Operation)> RequestHeaderMods = new();
        public string HostKey;
        private Lazy<Regex> patternLazy;
        public Regex Pattern => patternLazy?.Value;
        public string LiteralNeedle;
        public string[] ResourceTypes;
        public string[] ExcludedResourceTypes;
        public string[] RequestDomains;
        public string[] ExcludedRequestDomains;
        public string[] InitiatorDomains;
        public string[] ExcludedInitiatorDomains;
        public string DomainType;

        private bool RequiresInitiator => InitiatorDomains != null || ExcludedInitiatorDomains != null || DomainType != null;

        public static CompiledDnrRule Parse(string raw)
        {
            using var doc = JsonDocument.Parse(raw);
            var rule = doc.RootElement;
            if (!rule.TryGetProperty("condition", out var cond) || !rule.TryGetProperty("action", out var action)) return null;
            string actionType = GetStr(action, "type") ?? "";
            if (actionType != "block" && actionType != "redirect" && actionType != "allow" &&
                actionType != "modifyHeaders" && actionType != "upgradeScheme") return null;
            string redirectUrl = GetStr(action, "redirectUrl");
            string substitution = null;
            if (actionType == "redirect" && action.TryGetProperty("redirect", out var rd) && rd.ValueKind == JsonValueKind.Object)
            {
                redirectUrl = GetStr(rd, "url");
                substitution = GetStr(rd, "regexSubstitution");
            }
            var r = new CompiledDnrRule
            {
                Allow = actionType == "allow",
                Block = actionType == "block",
                UpgradeScheme = actionType == "upgradeScheme",
                RedirectUrl = redirectUrl,
                RedirectSubstitution = substitution,
                RuleId = rule.TryGetProperty("id", out var idEl) ? idEl.ToString() : "",
                Priority = rule.TryGetProperty("priority", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
                ResourceTypes = ReadArray(cond, "resourceTypes"),
                ExcludedResourceTypes = ReadArray(cond, "excludedResourceTypes"),
                RequestDomains = ReadArray(cond, "requestDomains"),
                ExcludedRequestDomains = ReadArray(cond, "excludedRequestDomains"),
                InitiatorDomains = ReadArray(cond, "initiatorDomains"),
                ExcludedInitiatorDomains = ReadArray(cond, "excludedInitiatorDomains"),
                DomainType = (GetStr(cond, "domainType") ?? "").ToLowerInvariant()
            };
            if (r.DomainType != "firstparty" && r.DomainType != "thirdparty") r.DomainType = null;
            if (actionType == "modifyHeaders" && action.TryGetProperty("requestHeaders", out var mods) && mods.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in mods.EnumerateArray())
                {
                    if (h.ValueKind != JsonValueKind.Object) continue;
                    string name = GetStr(h, "header");
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    r.RequestHeaderMods.Add((name, GetStr(h, "value") ?? "", GetStr(h, "operation") ?? "set"));
                }
            }
            bool caseSensitive = cond.TryGetProperty("isUrlFilterCaseSensitive", out var cs) && cs.ValueKind == JsonValueKind.True;
            var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
            string regex = GetStr(cond, "regexFilter");
            string filter = GetStr(cond, "urlFilter");
            if (!string.IsNullOrEmpty(regex))
            {
                r.patternLazy = new Lazy<Regex>(() => new Regex(regex, options, TimeSpan.FromMilliseconds(40)));
                r.LiteralNeedle = LongestLiteral(regex);
            }
            else if (!string.IsNullOrEmpty(filter))
            {
                r.HostKey = DomainAnchorOf(filter);
                r.patternLazy = new Lazy<Regex>(() => new Regex(BuildUrlFilterRegex(filter, caseSensitive), options, TimeSpan.FromMilliseconds(40)));
                r.LiteralNeedle = LongestLiteral(filter);
            }
            else return null; // 无条件 URL 规则的 DNR 语义需依赖发起方等完整上下文；保守起见忽略，避免误拦截主页。
            return r;
        }

        private static string[] ReadArray(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
                ? array.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray()
                : null;

        private static string DomainAnchorOf(string filter)
        {
            if (!filter.StartsWith("||", StringComparison.Ordinal)) return null;
            int i = 2;
            while (i < filter.Length)
            {
                char c = filter[i];
                if (c == '*' || c == '^' || c == '|' || c == '/' || c == ':' || c == '?' || c == '#') break;
                i++;
            }
            string host = filter.Substring(2, i - 2);
            return IsDomainLike(host) ? host.ToLowerInvariant() : null;
        }

        private static bool IsDomainLike(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length < 4) return false;
            foreach (char c in s)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-'))
                    return false;
            return s.IndexOf('.') >= 0;
        }

        private static string BuildUrlFilterRegex(string filter, bool caseSensitive)
        {
            var sb = new StringBuilder("^");
            int start = 0;
            if (filter.StartsWith("||", StringComparison.Ordinal))
            {
                sb.Append("(?:[a-z][a-z0-9+.-]*://)(?:[^/?#@]*\\.)?");
                start = 2;
            }
            else if (filter[0] == '|')
            {
                start = 1;
            }
            else sb.Append(".*?");

            int end = filter.Length;
            bool endAnchor = end > start + 1 && filter[end - 1] == '|';
            if (endAnchor) end--;
            var options = caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase;
            for (int i = start; i < end; i++)
            {
                char c = filter[i];
                if (c == '*') sb.Append(".*");
                else if (c == '^') sb.Append("(?:[:/?#&=.\\-_|~!@$^*;()\\[\\]{}+,'`]|$ )".Replace(" ", ""));
                else sb.Append(Regex.Escape(c.ToString()));
            }
            _ = options;
            if (endAnchor) sb.Append('$');
            return sb.ToString();
        }

        private static string LongestLiteral(string pattern)
        {
            int bestStart = -1, bestLen = 0, curStart = -1, curLen = 0;
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                bool special = c == '*' || c == '^' || c == '|' || c == '?' || c == '+' || c == '[' || c == ']' ||
                               c == '(' || c == ')' || c == '{' || c == '}' || c == '\\' || c == '$';
                if (special)
                {
                    if (curLen > bestLen) { bestLen = curLen; bestStart = curStart; }
                    curStart = -1; curLen = 0;
                }
                else
                {
                    if (curStart < 0) curStart = i;
                    curLen++;
                }
            }
            if (curLen > bestLen) { bestLen = curLen; bestStart = curStart; }
            return bestLen >= 2 ? pattern.Substring(bestStart, bestLen).ToLowerInvariant() : null;
        }

        private static string HostOf(string url)
        {
            try { return new Uri(url).Host.ToLowerInvariant(); }
            catch { return ""; }
        }

        private static bool DomainMatches(string host, string[] domains, bool any)
        {
            if (string.IsNullOrEmpty(host) || domains == null || domains.Length == 0) return false;
            foreach (var d in domains)
            {
                if (string.IsNullOrEmpty(d)) continue;
                string nd = d.ToLowerInvariant();
                bool hit = host.Equals(nd, StringComparison.Ordinal) || host.EndsWith("." + nd, StringComparison.Ordinal);
                if (hit == any) return hit;
            }
            return !any;
        }

        public bool Matches(string url, string resourceType, string initiator, string requestHost)
        {
            if (RequiresInitiator && string.IsNullOrEmpty(initiator)) return false;
            // CefSharp ResourceType 名称（MainFrame/SubFrame/XmlHttpRequest/...）映射为 DNR 小写类型。
            string type = resourceType?.ToLowerInvariant().Replace("xmlhttprequest", "xmlhttprequest")
                .Replace("mainframe", "main_frame").Replace("subframe", "sub_frame")
                .Replace("stylesheet", "stylesheet").Replace("csp_report", "csp_report") ?? "";
            if (ResourceTypes != null && ResourceTypes.Length > 0 && !ResourceTypes.Contains(type)) return false;
            if (ExcludedResourceTypes != null && ExcludedResourceTypes.Length > 0 && ExcludedResourceTypes.Contains(type)) return false;
            if (RequestDomains != null && RequestDomains.Length > 0 && !DomainMatches(requestHost, RequestDomains, true)) return false;
            if (ExcludedRequestDomains != null && ExcludedRequestDomains.Length > 0 && DomainMatches(requestHost, ExcludedRequestDomains, true)) return false;
            if (RequiresInitiator)
            {
                string initHost = HostOf(initiator);
                if (InitiatorDomains != null && InitiatorDomains.Length > 0 && !DomainMatches(initHost, InitiatorDomains, true)) return false;
                if (ExcludedInitiatorDomains != null && ExcludedInitiatorDomains.Length > 0 && DomainMatches(initHost, ExcludedInitiatorDomains, true)) return false;
                if (DomainType != null && !string.IsNullOrEmpty(initHost))
                {
                    bool sameSite = initHost.Equals(requestHost, StringComparison.Ordinal) ||
                        initHost.EndsWith("." + requestHost, StringComparison.Ordinal) ||
                        requestHost.EndsWith("." + initHost, StringComparison.Ordinal);
                    if (DomainType == "thirdparty" && sameSite) return false;
                    if (DomainType == "firstparty" && !sameSite) return false;
                }
            }
            if (Pattern == null) return false;
            if (!string.IsNullOrEmpty(LiteralNeedle) && url.IndexOf(LiteralNeedle, StringComparison.OrdinalIgnoreCase) < 0) return false;
            try { return Pattern.IsMatch(url); }
            catch { return false; }
        }
    }

    /// <summary>按域名后缀索引 || 规则，避免每次请求遍历 20 万条 AdGuard DNR 规则。</summary>
    private sealed class DnrRuleIndex
    {
        public readonly Dictionary<string, List<CompiledDnrRule>> HostRules = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<CompiledDnrRule> GenericRules = new();

        public static DnrRuleIndex Build(List<string> rawRules)
        {
            var index = new DnrRuleIndex();
            if (rawRules == null || rawRules.Count == 0) return index;
            int workers = Math.Min(4, Environment.ProcessorCount);
            if (workers <= 1 || rawRules.Count < 2000)
            {
                foreach (var raw in rawRules)
                {
                    CompiledDnrRule rule;
                    try { rule = CompiledDnrRule.Parse(raw); }
                    catch { continue; }
                    if (rule == null) continue;
                    if (!string.IsNullOrEmpty(rule.HostKey))
                    {
                        if (!index.HostRules.TryGetValue(rule.HostKey, out var list))
                            index.HostRules[rule.HostKey] = list = new List<CompiledDnrRule>();
                        list.Add(rule);
                    }
                    else index.GenericRules.Add(rule);
                }
                return index;
            }
            // 19 万条规则在后台多线程分段解析并合并，缩短启动预热耗时。
            var buckets = new DnrRuleIndex[workers];
            Parallel.For(0, workers, w =>
            {
                var local = new DnrRuleIndex();
                buckets[w] = local;
                int start = rawRules.Count * w / workers;
                int end = rawRules.Count * (w + 1) / workers;
                for (int i = start; i < end; i++)
                {
                    CompiledDnrRule rule;
                    try { rule = CompiledDnrRule.Parse(rawRules[i]); }
                    catch { continue; }
                    if (rule == null) continue;
                    if (!string.IsNullOrEmpty(rule.HostKey))
                    {
                        if (!local.HostRules.TryGetValue(rule.HostKey, out var list))
                            local.HostRules[rule.HostKey] = list = new List<CompiledDnrRule>();
                        list.Add(rule);
                    }
                    else local.GenericRules.Add(rule);
                }
            });
            foreach (var bucket in buckets)
            {
                foreach (var kv in bucket.HostRules)
                {
                    if (!index.HostRules.TryGetValue(kv.Key, out var list))
                        index.HostRules[kv.Key] = list = new List<CompiledDnrRule>();
                    list.AddRange(kv.Value);
                }
                index.GenericRules.AddRange(bucket.GenericRules);
            }
            return index;
        }

        public IEnumerable<CompiledDnrRule> Candidates(string requestHost)
        {
            if (!string.IsNullOrEmpty(requestHost))
            {
                string[] parts = requestHost.Split('.');
                for (int i = 0; i < parts.Length; i++)
                {
                    string suffix = string.Join(".", parts, i, parts.Length - i);
                    if (HostRules.TryGetValue(suffix, out var list))
                        foreach (var rule in list) yield return rule;
                }
            }
            foreach (var rule in GenericRules) yield return rule;
        }
    }

    private static readonly Dictionary<string, (int Count, DnrRuleIndex Index)> CompiledDnr = new(StringComparer.OrdinalIgnoreCase);

    private static int warmUpDone;

    private static void QueueWarmUpRules()
    {
        if (Interlocked.CompareExchange(ref warmUpDone, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // 首屏导航优先：错峰 2.5 秒再编译 19 万条 DNR 规则，并用低线程优先级降低对 UI/渲染的抢占。
                await Task.Delay(2500);
                System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.BelowNormal;
                WarmUpRules();
            }
            catch (Exception ex)
            {
                AppLog.Write("CEF-EXT", "预热 DNR 规则失败：" + ex.Message);
                Interlocked.Exchange(ref warmUpDone, 0);
            }
        });
    }

    private static bool TryGetCompiledRules(string key, out DnrRuleIndex index)
    {
        lock (Sync)
        {
            if (CompiledDnr.TryGetValue(key, out var cached)) { index = cached.Index; return true; }
        }
        index = null;
        return false;
    }

    private static readonly object CompileSync = new();
    private static readonly Dictionary<string, int> DnrRuleVersions = new(StringComparer.OrdinalIgnoreCase);

    private static void BumpDnrVersion(string key)
    {
        lock (Sync) DnrRuleVersions[key] = DnrRuleVersions.TryGetValue(key, out var v) ? v + 1 : 1;
    }

    private static int GetDnrVersion(string key)
    {
        lock (Sync) return DnrRuleVersions.TryGetValue(key, out var v) ? v : 0;
    }

    private static DnrRuleIndex GetCompiledRules(string key, List<string> rawRules)
    {
        lock (CompileSync)
        {
            lock (Sync)
                if (CompiledDnr.TryGetValue(key, out var cached) && cached.Count == rawRules.Count)
                    return cached.Index;
            var index = DnrRuleIndex.Build(rawRules);
            lock (Sync) CompiledDnr[key] = (rawRules.Count, index);
            return index;
        }
    }

    public static void WarmUpRules()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            AppLog.Write("CEF-EXT", "开始预热 DNR 规则");
            foreach (var ext in CefExtensionEngine.Extensions)
                if (ext.Enabled)
                {
                    CefExtensionEngine.EnsureDnrRules(ext);
                    var idx = GetCompiledRules(ext.Id, ext.DnrRules);
                    // 同时预热当前启用的静态规则集组合，避免首次导航请求在 IO 线程编译。
                    List<string> activeSets;
                    lock (Sync) activeSets = EnabledRulesets.TryGetValue(ext.Id, out var s) ? s.ToList() : null;
                    if (activeSets != null && activeSets.Count > 0 && ext.StaticDnrRulesets.Count > 0)
                    {
                        activeSets.Sort(StringComparer.OrdinalIgnoreCase);
                        string key = ext.Id + ":static:" + string.Join(",", activeSets);
                        var effective = new List<string>();
                        foreach (var setId in activeSets)
                            if (ext.StaticDnrRulesets.TryGetValue(setId, out var rs)) effective.AddRange(rs);
                        // 启用的静态规则集与默认集一致时直接复用已编译索引，避免重复编译 19 万条规则。
                        if (effective.Count == ext.DnrRules.Count && activeSets.Count >= ext.EnabledStaticRulesets.Count)
                            lock (Sync) CompiledDnr[key] = (ext.DnrRules.Count, idx);
                        else GetCompiledRules(key, effective);
                    }
                    AppLog.Write("CEF-EXT", "DNR 索引就绪 " + ext.Name + " 规则=" + ext.DnrRules.Count +
                        " 域名键=" + idx.HostRules.Count + " 通用=" + idx.GenericRules.Count +
                        " 耗时=" + sw.ElapsedMilliseconds + "ms");
                }
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "预热 DNR 规则失败：" + ex.Message); }
    }

    public static bool EvaluateRequest(string url, string method, string resourceType, string initiator, out string redirectUrl)
    {
        var decision = EvaluateRequestEx(url, method, resourceType, initiator);
        redirectUrl = decision.RedirectUrl;
        return decision.Block;
    }

    /// <summary>按 MV3 DNR 与 MV2 webRequest 计算拦截、重定向、协议升级与请求头修改决策。</summary>
    public static CefExtensionDnrDecision EvaluateRequestEx(string url, string method, string resourceType, string initiator, string tabUrl = null)
    {
        var result = new CefExtensionDnrDecision();
        if (string.IsNullOrWhiteSpace(url)) return result;
        string requestHost = "";
        try { requestHost = new Uri(url).Host.ToLowerInvariant(); } catch { }
        string accessUrl = tabUrl ?? initiator ?? url;
        foreach (var ext in CefExtensionEngine.Extensions)
        {
            if (!ext.Enabled || ext.Id == null) continue;
            // 绝不在 CEF IO 线程解析/编译数十 MB 的 DNR 规则；未就绪时直接放行并触发后台预热。
            if (!ext.DnrRulesLoaded || !TryGetCompiledRules(ext.Id, out var defaultIdx))
            {
                QueueWarmUpRules();
                continue;
            }
            // Edge 规则：扩展网站访问权限按标签页主页面生效，覆盖页面内全部子资源请求。
            if (!MainWindow.Current?.IsCefExtensionAllowedOnSite(ext.Id, accessUrl) == true) continue;

            CompiledDnrRule winner = null;
            void Consider(IEnumerable<CompiledDnrRule> rules)
            {
                foreach (var rule in rules)
                {
                    if (!rule.Matches(url, resourceType, initiator, requestHost)) continue;
                    if (winner == null || rule.Priority > winner.Priority ||
                        (rule.Priority == winner.Priority && winner.Allow && !rule.Allow))
                        winner = rule;
                }
            }
            List<string> activeSets;
            lock (Sync) activeSets = EnabledRulesets.TryGetValue(ext.Id, out var s) ? s.ToList() : null;
            if (activeSets != null && activeSets.Count > 0 && ext.StaticDnrRulesets.Count > 0)
            {
                activeSets.Sort(StringComparer.OrdinalIgnoreCase);
                string key = ext.Id + ":static:" + string.Join(",", activeSets);
                if (TryGetCompiledRules(key, out var staticIdx)) Consider(staticIdx.Candidates(requestHost));
                else QueueWarmUpRules();
            }
            else Consider(defaultIdx.Candidates(requestHost));
            List<string> dyn, sess;
            lock (Sync) { DynamicDnrRules.TryGetValue(ext.Id, out dyn); SessionDnrRules.TryGetValue(ext.Id, out sess); }
            if (dyn != null && dyn.Count > 0 && TryGetCompiledRules(ext.Id + ":dyn:" + GetDnrVersion(ext.Id + ":dyn"), out var dynIdx))
                Consider(dynIdx.Candidates(requestHost));
            if (sess != null && sess.Count > 0 && TryGetCompiledRules(ext.Id + ":sess:" + GetDnrVersion(ext.Id + ":sess"), out var sessIdx))
                Consider(sessIdx.Candidates(requestHost));
            if (winner != null)
            {
                if (winner.Allow) return result;
                result.Block = winner.Block;
                result.UpgradeScheme = winner.UpgradeScheme;
                result.MatchedRuleId = winner.RuleId;
                if (!string.IsNullOrWhiteSpace(winner.RedirectUrl)) result.RedirectUrl = winner.RedirectUrl;
                else if (!string.IsNullOrWhiteSpace(winner.RedirectSubstitution) && winner.Pattern != null)
                {
                    try { result.RedirectUrl = winner.Pattern.Replace(url, winner.RedirectSubstitution); } catch { }
                }
                if (winner.RequestHeaderMods.Count > 0) result.RequestHeaderMods.AddRange(winner.RequestHeaderMods);
                if (result.Block || !string.IsNullOrEmpty(result.RedirectUrl)) return result;
            }

            lock (Sync)
            {
                if (WebRequestBlocks.TryGetValue(ext.Id, out var blocks))
                    foreach (var (pattern, types) in blocks)
                    {
                        if (types.Count > 0 && !types.Contains(resourceType, StringComparer.OrdinalIgnoreCase)) continue;
                        if (CefExtensionEngine.MatchPattern(pattern, url)) { result.Block = true; return result; }
                    }
            }
        }
        return result;
    }

    /// <summary>将 webRequest 监听事件广播给已注册该阶段的扩展上下文。</summary>
    public static void NotifyWebRequest(string stage, string url, string method, string resourceType, int statusCode, string error, string tabUrl = null)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        List<string> targets;
        lock (Sync)
        {
            targets = WebRequestHooks.Keys.Where(k =>
                WebRequestHooks[k].Any(h => h.Stage == stage &&
                    (h.Types.Count == 0 || h.Types.Contains(resourceType, StringComparer.OrdinalIgnoreCase)) &&
                    CefExtensionEngine.MatchPattern(h.UrlPattern, url))).ToList();
        }
        string accessUrl = tabUrl ?? url;
        foreach (var extId in targets)
        {
            if (MainWindow.Current != null && !MainWindow.Current.IsCefExtensionAllowedOnSite(extId, accessUrl)) continue;
            Broadcast(extId, new
            {
                t = "webrequest", extId, stage, url, method, type = resourceType, tabId = 0,
                statusCode, error
            });
        }
    }

    /// <summary>取得 blocking onHeadersReceived 注册者希望追加的响应头。</summary>
    public static List<(string Name, string Value)> GetResponseHeaderMods(string url, string resourceType, string tabUrl = null)
    {
        var result = new List<(string, string)>();
        string accessUrl = tabUrl ?? url;
        lock (Sync)
        {
            foreach (var kv in WebRequestHooks)
            {
                if (MainWindow.Current != null && !MainWindow.Current.IsCefExtensionAllowedOnSite(kv.Key, accessUrl)) continue;
                foreach (var hook in kv.Value)
                    if (hook.Stage == "onHeadersReceived" && hook.Blocking &&
                        (hook.Types.Count == 0 || hook.Types.Contains(resourceType, StringComparer.OrdinalIgnoreCase)) &&
                        CefExtensionEngine.MatchPattern(hook.UrlPattern, url))
                        result.AddRange(hook.ResponseHeaders);
            }
        }
        return result;
    }

    private static string GetStr(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : -1;

    private static DateTime? TimeMs(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && d > 0)
            return DateTimeOffset.FromUnixTimeMilliseconds((long)d).LocalDateTime;
        if (v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), out var parsed))
            return parsed.LocalDateTime;
        return null;
    }

    /// <summary>浏览器记录一条历史时通知拥有 history 权限的扩展（chrome.history.onVisited）。</summary>
    public static void FireHistoryVisited(string url, string title)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(url) || url == "about:blank") return;
            var item = new
            {
                url,
                title = title ?? "",
                lastVisitTime = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeMilliseconds(),
                visitCount = 1,
                typedCount = 0,
                id = SuffixHashCore(url)
            };
            foreach (var ext in CefExtensionEngine.Extensions)
            {
                if (!ext.Enabled || !IsPermissionGranted(ext.Id, "history")) continue;
                Broadcast(ext.Id, new { t = "ext-history-visited", extId = ext.Id, item });
            }
        }
        catch { }
    }

    private static string SuffixHashCore(string value)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        return System.Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(value ?? ""))).Substring(0, 16).ToLowerInvariant();
    }
}
