// CEF 扩展引擎：在 Chromium Embedded Framework 上实现 CRX 解包、manifest 解析、content_scripts 注入、
// chrome-extension:// 资源服务与常用 chrome.* API 兼容桥，使扩展在独立 CEF 内核下可实际运行。
using CefSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chaoguang.Desktop.Cef;

public sealed class CefExtensionDescriptor
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool BuiltIn { get; set; }
    public string NewTabPage { get; set; }
}

public sealed class CefContentScript
{
    public List<string> Matches { get; } = new();
    public List<string> ExcludeMatches { get; } = new();
    public List<string> Js { get; } = new();
    public List<string> Css { get; } = new();
    public string RunAt { get; set; } = "document_idle";
    public bool AllFrames { get; set; } = true;
    public string World { get; set; } = "ISOLATED";
}

public sealed class CefExtensionInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Description { get; set; } = "";
    public string Folder { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool BuiltIn { get; set; }
    public string Incognito { get; set; } = "";
    public string ServiceWorker { get; set; } = "";
    public string PopupPage { get; set; } = "";
    public string OptionsPage { get; set; } = "";
    public string NewTabPage { get; set; } = "";
    public string SidePanelPage { get; set; } = "";
    public List<string> Permissions { get; } = new();
    public List<string> HostPermissions { get; } = new();
    public List<string> WebAccessibleResources { get; } = new();
    public List<CefContentScript> ContentScripts { get; } = new();
    public List<string> BackgroundScripts { get; } = new();
    public string BackgroundPage { get; set; } = "";
    public string ManifestVersion { get; set; } = "2";
    public string DefaultLocale { get; set; } = "";
    public List<string> DnrRules { get; } = new();
    public Dictionary<string, List<string>> StaticDnrRulesets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> EnabledStaticRulesets { get; } = new();
    internal readonly List<(string Id, string Path, bool Enabled)> DnrRuleResources = new();
    public volatile bool DnrRulesLoaded;
    public string ManifestJson { get; set; } = "{}";
    public string BridgeManifestJson { get; set; } = "{}";

    public bool IsMv2 => ManifestVersion == "2";

    // 后台入口：MV3 service_worker、MV2 background.scripts / background.page / background.scripts(数组)。
    public bool HasBackground => !string.IsNullOrWhiteSpace(ServiceWorker)
        || !string.IsNullOrWhiteSpace(BackgroundPage) || BackgroundScripts.Count > 0;

    public IEnumerable<string> BackgroundEntryScripts()
    {
        if (!string.IsNullOrWhiteSpace(ServiceWorker)) yield return ServiceWorker;
        if (!string.IsNullOrWhiteSpace(BackgroundPage)) yield return BackgroundPage;
        foreach (var s in BackgroundScripts) yield return s;
    }

    public static CefExtensionInfo Load(CefExtensionDescriptor descriptor)
    {
        var ext = new CefExtensionInfo
        {
            Id = descriptor.Id,
            Name = descriptor.Name,
            Folder = descriptor.Folder,
            Enabled = descriptor.Enabled,
            BuiltIn = descriptor.BuiltIn,
            NewTabPage = descriptor.NewTabPage
        };
        if (string.IsNullOrWhiteSpace(ext.Folder)) return ext;
        string manifestPath = Path.Combine(ext.Folder, "manifest.json");
        if (!File.Exists(manifestPath)) return ext;
        try
        {
            string json = File.ReadAllText(manifestPath, Encoding.UTF8);
            ext.ManifestJson = json;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ext;

            ext.Name = GetString(root, "name") ?? ext.Name;
            ext.Version = GetString(root, "version") ?? "";
            ext.Description = GetString(root, "description") ?? "";
            ext.Incognito = GetString(root, "incognito") ?? "";
            if (root.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object)
                ext.PopupPage = GetString(action, "default_popup");
            if (string.IsNullOrEmpty(ext.PopupPage) && root.TryGetProperty("browser_action", out var browserAction) && browserAction.ValueKind == JsonValueKind.Object)
                ext.PopupPage = GetString(browserAction, "default_popup");
            ext.OptionsPage = GetString(root, "options_page");
            if (root.TryGetProperty("options_ui", out var optionsUi) && optionsUi.ValueKind == JsonValueKind.Object)
                ext.OptionsPage = GetString(optionsUi, "page") ?? ext.OptionsPage;
            if (root.TryGetProperty("chrome_url_overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Object)
                ext.NewTabPage = GetString(overrides, "newtab") ?? ext.NewTabPage;
            if (root.TryGetProperty("side_panel", out var sidePanel) && sidePanel.ValueKind == JsonValueKind.Object)
                ext.SidePanelPage = GetString(sidePanel, "default_path");
            if (root.TryGetProperty("background", out var background) && background.ValueKind == JsonValueKind.Object)
            {
                ext.ServiceWorker = GetString(background, "service_worker");
                ext.BackgroundPage = GetString(background, "page");
                ReadStringArray(background, "scripts", ext.BackgroundScripts);
            }
            ext.ManifestVersion = GetString(root, "manifest_version") ?? (ext.ServiceWorker != null || root.TryGetProperty("host_permissions", out _) ? "3" : "2");
            ext.DefaultLocale = GetString(root, "default_locale") ?? "";

            ReadStringArray(root, "permissions", ext.Permissions);
            ReadStringArray(root, "host_permissions", ext.HostPermissions);
            if (root.TryGetProperty("web_accessible_resources", out var war))
            {
                if (war.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in war.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String) ext.WebAccessibleResources.Add(item.GetString() ?? "");
                        else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("resources", out var res) && res.ValueKind == JsonValueKind.Array)
                            foreach (var r in res.EnumerateArray()) if (r.ValueKind == JsonValueKind.String) ext.WebAccessibleResources.Add(r.GetString() ?? "");
                    }
                }
            }
            if (root.TryGetProperty("content_scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in scripts.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var cs = new CefContentScript
                    {
                        RunAt = GetString(entry, "run_at") ?? "document_idle",
                        AllFrames = !entry.TryGetProperty("all_frames", out var af) || af.ValueKind != JsonValueKind.False,
                        World = GetString(entry, "world") ?? "ISOLATED"
                    };
                    ReadStringArray(entry, "matches", cs.Matches);
                    ReadStringArray(entry, "exclude_matches", cs.ExcludeMatches);
                    ReadStringArray(entry, "js", cs.Js);
                    ReadStringArray(entry, "css", cs.Css);
                    if ((cs.Js.Count > 0 || cs.Css.Count > 0) && cs.Matches.Count > 0) ext.ContentScripts.Add(cs);
                }
            }
            if (root.TryGetProperty("declarative_net_request", out var dnr) && dnr.ValueKind == JsonValueKind.Object
                && dnr.TryGetProperty("rule_resources", out var ruleResources) && ruleResources.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in ruleResources.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    bool enabled = !(entry.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.False);
                    string id = GetString(entry, "id") ?? "";
                    string rulePath = GetString(entry, "path");
                    if (string.IsNullOrWhiteSpace(rulePath)) continue;
                    // 规则集可能达数十 MB，延迟到后台线程按需加载，避免拖慢程序进入速度。
                    ext.DnrRuleResources.Add((id, rulePath, enabled));
                    if (enabled && !string.IsNullOrWhiteSpace(id)) ext.EnabledStaticRulesets.Add(id);
                }
            }
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "解析扩展 " + ext.Name + " 失败：" + ex.Message); }
        ext.BridgeManifestJson = BuildBridgeManifest(ext);
        return ext;
    }

    // chrome.i18n.getMessage 读取 _locales/<default_locale>/messages.json，并附带当前界面语言。
    private static string BuildBridgeManifest(CefExtensionInfo ext)
    {
        try
        {
            using var doc = JsonDocument.Parse(ext.ManifestJson);
            var clone = doc.RootElement.Clone();
            var messages = new Dictionary<string, object>();
            string locale = AppLanguage.Current;
            string folder = Path.Combine(ext.Folder, "_locales", locale, "messages.json");
            if (!File.Exists(folder) && !string.IsNullOrWhiteSpace(ext.DefaultLocale))
                folder = Path.Combine(ext.Folder, "_locales", ext.DefaultLocale, "messages.json");
            if (File.Exists(folder))
            {
                using var locales = JsonDocument.Parse(File.ReadAllText(folder, Encoding.UTF8));
                if (locales.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in locales.RootElement.EnumerateObject())
                        messages[p.Name] = p.Value.Clone();
            }
            var payload = new Dictionary<string, object>();
            foreach (var p in clone.EnumerateObject()) payload[p.Name] = p.Value.Clone();
            payload["__acceptLanguage"] = locale;
            payload["__i18n"] = messages;
            JsonElement appNameEl = default;
            if (messages.TryGetValue("__MSG_appName__", out var a1) && a1 is JsonElement e1) appNameEl = e1;
            else if (messages.TryGetValue("appName", out var a2) && a2 is JsonElement e2) appNameEl = e2;
            if (appNameEl.ValueKind == JsonValueKind.Object)
            {
                string localized = appNameEl.TryGetProperty("message", out var m) ? m.GetString() : null;
                if (!string.IsNullOrWhiteSpace(localized)) payload["name"] = localized;
            }
            return JsonSerializer.Serialize(payload);
        }
        catch { return ext.ManifestJson; }
    }

    internal static string GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void ReadStringArray(JsonElement obj, string name, List<string> target)
    {
        if (!obj.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array) return;
        foreach (var item in array.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) target.Add(item.GetString() ?? "");
    }
}

public static class CefExtensionEngine
{
    // Chromium 内部 chrome-extension:// 协议在无 CEF 原生扩展注册时会直接 ERR_BLOCKED_BY_CLIENT，
    // 因此扩展后台、popup 与选项页统一通过 loopback 虚拟 HTTP 源由 GetResourceHandler 接管；
    // 使用 127.0.0.1 与本机调试服务同属 loopback 地址空间，避免 Private Network Access 阻断扩展请求。
    // 使用 HTTPS 虚拟源：CEF 在 GetResourceHandler 中直接拦截，不经过网络与 TLS；
    // 相对 HTTP loopback，HTTPS 页面与 chrome-error:// 错误页不会触发 Mixed Content 拦截。
    public const string VirtualOrigin = "https://cg-ext.local/__cg_ext";

    public static string ToVirtualUrl(string extId, string relative) =>
        VirtualOrigin + "/" + extId + "/" + (relative ?? "").TrimStart('/');

    public static bool TryParseVirtualUrl(string url, out string extId, out string relative)
    {
        extId = ""; relative = "";
        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith(VirtualOrigin + "/", StringComparison.OrdinalIgnoreCase)) return false;
        string rest = url.Substring((VirtualOrigin + "/").Length).Split('?', '#')[0];
        int slash = rest.IndexOf('/');
        if (slash <= 0) return false;
        extId = Uri.UnescapeDataString(rest.Substring(0, slash));
        relative = Uri.UnescapeDataString(rest.Substring(slash + 1));
        return !string.IsNullOrEmpty(extId) && !string.IsNullOrEmpty(relative);
    }

    private static readonly object Sync = new();
    private static readonly List<CefExtensionInfo> Loaded = new();
    private static readonly Dictionary<string, Regex> PatternCache = new();
    private static readonly Dictionary<string, (DateTime Stamp, string Text)> TextCache = new();
    private static readonly Dictionary<string, string> BridgeInitCache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> DocumentScriptCache = new(StringComparer.Ordinal);
    private static DateTime lastLoadUtc = DateTime.MinValue;

    public static IReadOnlyList<CefExtensionInfo> Extensions
    {
        get { EnsureLoaded(force: false); lock (Sync) return Loaded.ToList(); }
    }

    public static void Invalidate()
    {
        lock (Sync)
        {
            Loaded.Clear();
            lastLoadUtc = DateTime.MinValue;
            BridgeInitCache.Clear();
            DocumentScriptCache.Clear();
        }
    }

    /// <summary>站点访问范围或单击临时授权变化时调用，丢弃按 URL 缓存的文档注入脚本。</summary>
    public static void InvalidateDocumentScripts()
    {
        lock (Sync) DocumentScriptCache.Clear();
    }

    public static CefExtensionInfo Find(string id) => Extensions.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

    public static void EnsureLoaded(bool force = true)
    {
        var window = MainWindow.Current;
        if (window == null) return;
        if (!force && (DateTime.UtcNow - lastLoadUtc).TotalSeconds < 2) return;
        var descriptors = window.GetCefExtensionDescriptors();
        var list = new List<CefExtensionInfo>();
        foreach (var descriptor in descriptors)
        {
            try { list.Add(CefExtensionInfo.Load(descriptor)); }
            catch (Exception ex) { AppLog.Write("CEF-EXT", "加载扩展失败：" + ex.Message); }
        }
        lock (Sync) { Loaded.Clear(); Loaded.AddRange(list); lastLoadUtc = DateTime.UtcNow; }
    }

    /// <summary>按需解析扩展的静态 DNR 规则集（数十 MB JSON），只解析一次。</summary>
    public static void EnsureDnrRules(CefExtensionInfo ext)
    {
        if (ext == null || ext.DnrRulesLoaded || ext.DnrRuleResources.Count == 0) return;
        lock (ext)
        {
            if (ext.DnrRulesLoaded) return;
            foreach (var (id, rulePath, enabled) in ext.DnrRuleResources)
            {
                string full = ResolveExtensionPath(ext, rulePath);
                if (full == null) continue;
                try
                {
                    using var ruleDoc = JsonDocument.Parse(File.ReadAllText(full, Encoding.UTF8));
                    if (ruleDoc.RootElement.ValueKind != JsonValueKind.Array) continue;
                    var rules = new List<string>();
                    foreach (var rule in ruleDoc.RootElement.EnumerateArray())
                        if (rule.ValueKind == JsonValueKind.Object) rules.Add(rule.GetRawText());
                    if (!string.IsNullOrEmpty(id)) ext.StaticDnrRulesets[id] = rules;
                    if (enabled)
                    {
                        if (!string.IsNullOrEmpty(id)) ext.EnabledStaticRulesets.Add(id);
                        ext.DnrRules.AddRange(rules);
                    }
                }
                catch (Exception ex) { AppLog.Write("CEF-EXT", "解析 DNR 规则集失败：" + ex.Message); }
            }
            ext.DnrRulesLoaded = true;
        }
    }

    // Chrome 匹配模式 -> 正则：<all_urls>、*://*.example.com/*、https://*/* 等。
    public static bool MatchPattern(string pattern, string url)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern == "<all_urls>") return true;
        if (string.IsNullOrWhiteSpace(url)) return false;
        try
        {
            Regex regex;
            lock (Sync)
            {
                if (!PatternCache.TryGetValue(pattern, out regex))
                {
                    string p = pattern.Trim();
                    int schemeSep = p.IndexOf("://", StringComparison.Ordinal);
                    if (schemeSep < 0) return false;
                    string scheme = p.Substring(0, schemeSep);
                    string rest = p.Substring(schemeSep + 3);
                    int slash = rest.IndexOf('/');
                    string host = slash < 0 ? rest : rest.Substring(0, slash);
                    string path = slash < 0 ? "/*" : rest.Substring(slash);
                    string schemeRe = scheme == "*" ? "(https?|file|ftp|chrome-extension)" : Regex.Escape(scheme);
                    string hostRe;
                    if (host == "*") hostRe = "[^/]*";
                    else if (host.StartsWith("*.", StringComparison.Ordinal))
                        hostRe = "([^/]*\\.)?" + Regex.Escape(host.Substring(2));
                    else hostRe = Regex.Escape(host);
                    string pathRe = Regex.Escape(path).Replace("\\*", ".*") + "([?#].*)?$";
                    regex = new Regex("^" + schemeRe + "://" + hostRe + pathRe, RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    PatternCache[pattern] = regex;
                }
            }
            return regex.IsMatch(url);
        }
        catch { return false; }
    }

    private static bool IsAllowedOnSite(CefExtensionInfo ext, string url)
    {
        if (!ext.Enabled || MainWindow.Current == null) return false;
        return MainWindow.Current.IsCefExtensionAllowedOnSite(ext.Id, url);
    }


    /// <summary>判断扩展的 host_permissions（及 MV2 写在 permissions 中的 host pattern）是否允许访问目标地址。</summary>
    public static bool MatchesHostPermission(CefExtensionInfo ext, string url)
    {
        if (ext == null || !ext.Enabled || string.IsNullOrWhiteSpace(url)) return false;
        foreach (var pattern in ext.HostPermissions)
            if (MatchPattern(pattern, url) && CefExtensionRuntime.IsPermissionGranted(ext.Id, pattern)) return true;
        // MV2 扩展的 host 权限声明在 permissions 中（如 *://*/*），Edge 对其与 MV3 host_permissions 同等授权。
        foreach (var pattern in ext.Permissions)
            if (MatchPattern(pattern, url) && CefExtensionRuntime.IsPermissionGranted(ext.Id, pattern)) return true;
        if (ext.Permissions.Any(p => p == "<all_urls>") && CefExtensionRuntime.IsPermissionGranted(ext.Id, "<all_urls>")) return true;
        return false;
    }

    private static bool ScriptMatches(CefContentScript cs, string url)
    {
        if (!cs.Matches.Any(m => MatchPattern(m, url))) return false;
        return !cs.ExcludeMatches.Any(m => MatchPattern(m, url));
    }

    public static bool IsWebAccessible(CefExtensionInfo ext, string relativePath)
    {
        string path = relativePath.TrimStart('/');
        foreach (var pattern in ext.WebAccessibleResources)
        {
            string p = pattern.TrimStart('/');
            if (p == path) return true;
            if (p.EndsWith("/*", StringComparison.Ordinal) && path.StartsWith(p.Substring(0, p.Length - 1), StringComparison.OrdinalIgnoreCase)) return true;
            if (Regex.IsMatch(path, "^" + Regex.Escape(p).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase)) return true;
        }
        return false;
    }

    private static string bridgeFactoryScript;

    // 从程序集资源加载独立维护的 chrome.* 兼容桥脚本，避免 C# 字符串转义与多扩展串号。
    public static string BridgeFactoryScript
    {
        get
        {
            if (bridgeFactoryScript != null) return bridgeFactoryScript;
            try
            {
                var assembly = typeof(CefExtensionEngine).Assembly;
                using var stream = assembly.GetManifestResourceStream("Chaoguang.Desktop.CefCompat.chrome-bridge.js");
                if (stream != null)
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    return bridgeFactoryScript = reader.ReadToEnd();
                }
            }
            catch (Exception ex) { AppLog.Write("CEF-EXT", "加载 chrome 兼容桥资源失败：" + ex.Message); }
            return bridgeFactoryScript = "";
        }
    }

    public static string BuildChromeBridge(CefExtensionInfo ext, bool background = false, bool assignWindowChrome = true)
    {
        string idJson = JsonSerializer.Serialize(ext.Id);
        string manifestJson = JsonSerializer.Serialize(ext.BridgeManifestJson ?? ext.ManifestJson);
        string modeJson = JsonSerializer.Serialize(background ? "background" : "content");
        string make = "window.__cgBridgeFactory(" + idJson + ", " + modeJson + ", " +
            JsonSerializer.Serialize(ext.ManifestVersion) + ", " + manifestJson + ", " +
            JsonSerializer.Serialize(VirtualOrigin) + ");";
        if (assignWindowChrome) make += "\nwindow.chrome = window.__cgExtBridges[" + idJson + "];";
        return BridgeFactoryScript + "\n" + make;
    }

    private static string BuildBridgeInitializer(CefExtensionInfo ext, bool background, bool assignWindowChrome)
    {
        string key = ext.Id + "|" + (background ? "bg" : "cs") + "|" + (assignWindowChrome ? "1" : "0");
        lock (Sync)
            if (BridgeInitCache.TryGetValue(key, out var cached)) return cached;
        string script = "window.__cgBridgeFactory(" + JsonSerializer.Serialize(ext.Id) + ", " +
            JsonSerializer.Serialize(background ? "background" : "content") + ", " +
            JsonSerializer.Serialize(ext.ManifestVersion) + ", " +
            JsonSerializer.Serialize(ext.BridgeManifestJson ?? ext.ManifestJson) + ", " +
            JsonSerializer.Serialize(VirtualOrigin) + ");" +
            (assignWindowChrome ? "\nwindow.chrome = window.__cgExtBridges[" + JsonSerializer.Serialize(ext.Id) + "];" : "");
        lock (Sync)
        {
            if (BridgeInitCache.Count > 200) BridgeInitCache.Clear();
            BridgeInitCache[key] = script;
        }
        return script;
    }

    private static bool TryGetExtensionPage(string url, out CefExtensionInfo ext)
    {
        ext = null;
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "chrome-extension")
        {
            ext = Find(uri.Host);
            if (ext != null) return true;
        }
        if (TryParseVirtualUrl(url, out var id, out _))
        {
            ext = Find(id);
            if (ext != null) return true;
        }
        ext = null;
        return false;
    }

    /// <summary>为指定文档生成 chrome.* 桥与所有匹配的 content_scripts 注入脚本（按扩展隔离 chrome 对象）。</summary>
    public static string BuildDocumentScript(string frameUrl, bool isMainFrame, string tabUrl = null)
    {
        EnsureLoaded(false);
        if (string.IsNullOrWhiteSpace(frameUrl) || frameUrl == "about:blank") return "";
        string cacheKey = (tabUrl ?? frameUrl) + "\n" + frameUrl + "\n" + (isMainFrame ? "1" : "0");
        lock (Sync)
            if (DocumentScriptCache.TryGetValue(cacheKey, out var cached)) return cached;

        var sb = new StringBuilder();
        sb.AppendLine(BridgeFactoryScript);

        // 扩展自身页面（含虚拟源）已在 CreateResourceHandler 注入该扩展的 window.chrome，
        // 此处仅确保桥幂等存在，不再注入 content_scripts 以免扩展脚本重复挂载到自身新标签页。
        if (TryGetExtensionPage(frameUrl, out var pageExt))
        {
            sb.AppendLine(BuildBridgeInitializer(pageExt, background: false, assignWindowChrome: true));
            return CacheDocumentScript(cacheKey, sb.ToString());
        }

        // Edge 的站点访问范围针对整张标签页，iframe 中的子资源/内容脚本跟随主页面授权。
        string pageForAccess = isMainFrame ? frameUrl : (tabUrl ?? frameUrl);
        var allowed = Extensions.Where(ext => IsAllowedOnSite(ext, pageForAccess)).ToList();
        foreach (var ext in allowed)
        {
            var blocks = new List<string>();
            string bridgeArg = "window.__cgExtBridges[" + JsonSerializer.Serialize(ext.Id) + "]";
            foreach (var cs in ext.ContentScripts)
            {
                if (!cs.AllFrames && !isMainFrame) continue;
                if (!ScriptMatches(cs, frameUrl)) continue;
                foreach (var css in cs.Css)
                {
                    string text = ReadExtensionText(ext, css);
                    if (string.IsNullOrEmpty(text)) continue;
                    text = RewriteExtensionUrls(text, ext.Id);
                    blocks.Add("(function(){try{var __s=document.createElement('style');__s.textContent=" +
                        JsonSerializer.Serialize(text) + ";(document.head||document.documentElement).appendChild(__s);}catch(e){}})();");
                }
                foreach (var js in cs.Js)
                {
                    string code = ReadExtensionText(ext, js);
                    if (string.IsNullOrEmpty(code)) continue;
                    // 直接以内联 IIFE 注入，不使用 eval：严格 CSP（script-src 无 unsafe-eval）的网站
                    // 会拒绝 eval，导致扩展脚本整体失效；内联函数与 Edge 的 content_scripts 行为一致。
                    string runner = "(function(chrome){var __prevChrome=window.chrome;window.chrome=chrome;try{" + code +
                        "\n}catch(e){try{console.warn('扩展脚本 " + JsonSerializer.Serialize(ext.Name + "/" + js) +
                        " 执行失败:',e);}catch(_){}}finally{window.chrome=__prevChrome;}})(" + bridgeArg + ");";
                    if (string.Equals(cs.RunAt, "document_start", StringComparison.OrdinalIgnoreCase))
                    {
                        blocks.Add(runner);
                    }
                    else if (string.Equals(cs.RunAt, "document_end", StringComparison.OrdinalIgnoreCase))
                    {
                        blocks.Add("(function(){function __r(){" + runner +
                            "}if(document.readyState==='loading'){document.addEventListener('DOMContentLoaded',__r,{once:true});}else{__r();}})();");
                    }
                    else
                    {
                        blocks.Add("(function(){function __r(){" + runner +
                            "}function __s(){setTimeout(__r,0);}" +
                            "if(document.readyState==='complete'||document.readyState==='interactive'){__s();}" +
                            "else{document.addEventListener('DOMContentLoaded',__s,{once:true});}})();");
                    }
                }
            }
            // 只为在本 frame 真正有 content_scripts 的扩展创建桥实例，避免多 iframe 页面重复注入无关扩展数据。
            if (blocks.Count == 0) continue;
            sb.AppendLine(BuildBridgeInitializer(ext, background: false, assignWindowChrome: false));
            foreach (var block in blocks) sb.AppendLine(block);
        }
        // 网页主世界不暴露任何扩展的 window.chrome，content_scripts 仅通过各自闭包参数访问隔离实例，
        // 避免内置扩展动态注入的页面脚本借用其它扩展的 chrome.runtime.id 并污染其消息通道。
        return CacheDocumentScript(cacheKey, sb.ToString());
    }

    private static string CacheDocumentScript(string key, string script)
    {
        lock (Sync)
        {
            if (DocumentScriptCache.Count > 128) DocumentScriptCache.Clear();
            DocumentScriptCache[key] = script;
        }
        return script;
    }

    internal static string ReadExtensionText(CefExtensionInfo ext, string relative)
    {
        try
        {
            string path = ResolveExtensionPath(ext, relative);
            if (path == null) return null;
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            lock (Sync)
            {
                if (TextCache.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Text;
            }
            string text = File.ReadAllText(path, Encoding.UTF8);
            lock (Sync)
            {
                if (TextCache.Count > 400) TextCache.Clear();
                TextCache[path] = (stamp, text);
            }
            return text;
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "读取扩展资源失败：" + ex.Message); return null; }
    }

    internal static string ResolveExtensionPath(CefExtensionInfo ext, string relative)
    {
        if (ext == null || string.IsNullOrWhiteSpace(ext.Folder) || string.IsNullOrWhiteSpace(relative)) return null;
        string clean = relative.Split('?', '#')[0].Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(ext.Folder, clean));
        string root = Path.GetFullPath(ext.Folder);
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    /// <summary>生成 MV2 background page/scripts 或 MV3 service_worker 的隐藏后台页面。</summary>
    private static IResourceHandler BuildBackgroundPage(CefExtensionInfo ext)
    {
        string bridge = "<script>" + BuildChromeBridge(ext, background: true) + "</script>";
        string html;
        if (ext.IsMv2 && !string.IsNullOrWhiteSpace(ext.BackgroundPage))
        {
            string pagePath = ResolveExtensionPath(ext, ext.BackgroundPage);
            if (pagePath != null)
            {
                html = File.ReadAllText(pagePath, Encoding.UTF8);
                if (html.Contains("<head", StringComparison.OrdinalIgnoreCase))
                    html = Regex.Replace(html, "(<head[^>]*>)", m => m.Value + bridge, RegexOptions.IgnoreCase);
                else html = bridge + html;
                return CreateExtensionResponse(html, "text/html");
            }
        }
        var sb = new StringBuilder("<!doctype html><html><head><meta charset=\"utf-8\">");
        sb.Append(bridge);
        sb.Append("</head><body>");
        if (!string.IsNullOrWhiteSpace(ext.ServiceWorker))
        {
            string type = "";
            try
            {
                using var doc = JsonDocument.Parse(ext.ManifestJson);
                if (doc.RootElement.TryGetProperty("background", out var bg) && bg.ValueKind == JsonValueKind.Object && CefExtensionInfo.GetString(bg, "type") == "module")
                    type = " type=\"module\"";
            }
            catch { }
            sb.Append("<script").Append(type).Append(" src=\"").Append(Uri.EscapeDataString(ext.ServiceWorker)).Append("\"></script>");
        }
        foreach (var script in ext.BackgroundScripts)
            sb.Append("<script src=\"").Append(Uri.EscapeDataString(script)).Append("\"></script>");
        sb.Append("</body></html>");
        html = sb.ToString();
        return CreateExtensionResponse(html, "text/html");
    }

    private static readonly Dictionary<string, (DateTime Stamp, string Text)> RewriteCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>改写扩展资源中的 chrome-extension:// 与根相对资源路径为 CEF 虚拟源绝对地址。</summary>
    private static string RewriteExtensionUrls(string text, string id)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string baseUrl = VirtualOrigin + "/" + id + "/";
        if (text.IndexOf("chrome-extension://", StringComparison.OrdinalIgnoreCase) >= 0)
            text = Regex.Replace(text, "chrome-extension://" + Regex.Escape(id) + "/", baseUrl, RegexOptions.IgnoreCase);
        // 内容脚本注入的 CSS 与扩展页面常使用根相对路径（如 url(/project-assets/...)），
        // 在 chrome-extension:// 下指向扩展根目录；改写为同源 __cg_asset 相对地址，
        // 避免跨源请求触发 LocalNetwork 权限弹窗或 Mixed Content / CORS 拦截。
        string assetBase = "__cg_asset?extId=" + Uri.EscapeDataString(id) + "&p=";
        // 仅匹配 CSS 中全局小写的 url(/...)，避免误伤 JS 的 new URL(/regex/)。
        text = Regex.Replace(text, @"((?<![A-Za-z0-9_-])url\(\s*[""']?)/", m => m.Groups[1].Value + assetBase);
        text = Regex.Replace(text, @"((?:src|href)\s*=\s*[""'])/", m => m.Groups[1].Value + assetBase, RegexOptions.IgnoreCase);
        return text;
    }

    internal static string ReadRewrittenExtensionText(CefExtensionInfo ext, string path, string id)
    {
        string raw;
        try { raw = File.ReadAllText(path, Encoding.UTF8); }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "读取扩展资源失败：" + ex.Message); return null; }
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        lock (Sync)
        {
            if (RewriteCache.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Text;
        }
        string rewritten = RewriteExtensionUrls(raw, id);
        lock (Sync)
        {
            if (RewriteCache.Count > 120) RewriteCache.Clear();
            RewriteCache[path] = (stamp, rewritten);
        }
        return rewritten;
    }

    /// <summary>生成带 CORS 头的扩展响应；宿主网页通过 fetch 加载 content_scripts 时必须允许跨域读取。</summary>
    private static IResourceHandler CreateExtensionResponse(string text, string mime, int status = 200, string statusText = "OK")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
        var handler = new ResourceHandler(mime, new MemoryStream(bytes), autoDisposeStream: true, "UTF-8")
        {
            StatusCode = status, StatusText = statusText, ResponseLength = bytes.Length
        };
        handler.Headers["Access-Control-Allow-Origin"] = "*";
        handler.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
        handler.Headers["Access-Control-Allow-Headers"] = "*";
        handler.Headers["Cache-Control"] = "no-store";
        return handler;
    }

    /// <summary>为 chrome-extension:// 或 loopback 虚拟源请求生成资源处理器；HTML 页面自动注入 chrome.* 兼容桥。</summary>
    public static IResourceHandler CreateResourceHandler(IFrame frame, string url, string tabUrl = null)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
            string id;
            if (uri.Scheme == "chrome-extension") id = uri.Host;
            else if (TryParseVirtualUrl(url, out var virtualId, out _)) id = virtualId;
            else return null;
            var ext = Find(id);
            if (ext == null || !ext.Enabled) return null;
            string relative = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
            if (string.IsNullOrEmpty(relative)) relative = "index.html";
            if (relative == "__cg_background.html")
                return BuildBackgroundPage(ext);
            string path = ResolveExtensionPath(ext, relative);
            if (path == null)
            {
                AppLog.Write("CEF-EXT", "扩展资源缺失 404 url=" + url + " relative=" + relative);
                return new ResourceHandler("text/plain", new MemoryStream(), autoDisposeStream: true)
                { StatusCode = 404, StatusText = "Not Found", ResponseLength = 0 };
            }

            string requester = frame?.Url;
            bool sameExtension = requester != null && (requester.StartsWith("chrome-extension://" + id + "/", StringComparison.OrdinalIgnoreCase) ||
                requester.StartsWith(VirtualOrigin + "/" + id + "/", StringComparison.OrdinalIgnoreCase));
            if (requester != null && requester.StartsWith(VirtualOrigin + "/", StringComparison.OrdinalIgnoreCase))
                requester = "chrome-extension://" + Uri.UnescapeDataString(requester.Substring((VirtualOrigin + "/").Length).Split('/')[0]) + "/" +
                    Uri.UnescapeDataString(requester.Substring((VirtualOrigin + "/").Length).Split(new[] { '/' }, 2).ElementAtOrDefault(1) ?? "");
            // 内容脚本通过 __cg_asset 加载扩展资源时，requester 可能是第三方 iframe，
            // 站点授权应按整张标签页的主页面判定；只有 web_accessible_resources 才放宽到任意站点。
            string accessContext = tabUrl ?? requester;
            if (!sameExtension && !IsAllowedOnSite(ext, accessContext) && !IsWebAccessible(ext, relative))
            {
                AppLog.Write("CEF-EXT", "扩展资源拒绝 403 url=" + url + " requester=" + requester);
                return ResourceHandler.FromByteArray(Encoding.UTF8.GetBytes("Forbidden"), "text/plain", "UTF-8");
            }

            string mime = CefSharp.Cef.GetMimeType(Path.GetExtension(path));
            if (string.Equals(Path.GetExtension(path), ".html", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetExtension(path), ".htm", StringComparison.OrdinalIgnoreCase))
            {
                string html = ReadRewrittenExtensionText(ext, path, id) ?? "";
                string bridge = "<script>" + BuildChromeBridge(ext) + "</script>";
                if (html.Contains("<head", StringComparison.OrdinalIgnoreCase))
                    html = Regex.Replace(html, "(<head[^>]*>)", m => m.Value + bridge, RegexOptions.IgnoreCase);
                else html = bridge + html;
                return CreateExtensionResponse(html, "text/html");
            }
            string extName = Path.GetExtension(path);
            if (string.Equals(extName, ".js", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extName, ".mjs", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(extName, ".css", StringComparison.OrdinalIgnoreCase))
            {
                string text = ReadRewrittenExtensionText(ext, path, id);
                if (text != null) return CreateExtensionResponse(text, mime);
            }
            var bytes = File.ReadAllBytes(path);
            var result = new ResourceHandler(mime, new MemoryStream(bytes), autoDisposeStream: true)
            {
                StatusCode = 200, StatusText = "OK", ResponseLength = bytes.Length
            };
            result.Headers["Access-Control-Allow-Origin"] = "*";
            return result;
        }
        catch (Exception ex)
        {
            AppLog.Write("CEF-EXT", "处理扩展资源失败：" + ex.Message);
            return null;
        }
    }
}

public sealed class CefExtensionSchemeHandlerFactory : ISchemeHandlerFactory
{
    public IResourceHandler Create(IBrowser browser, IFrame frame, string schemeName, IRequest request)
    {
        string url = request?.Url ?? "";
        if (url.Contains("__cg_msg", StringComparison.OrdinalIgnoreCase))
            return CefExtensionRuntime.HandleBridgeRequest(url, request?.PostData, null, browser, frame);
        return CefExtensionEngine.CreateResourceHandler(frame, url);
    }
}
