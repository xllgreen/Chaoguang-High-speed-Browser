using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Chaoguang.Desktop;

/// <summary>内置广告/跟踪器拦截器（基于 WebView2 资源请求过滤，非第三方扩展）。</summary>
internal static class AdBlocker
{
    public static bool Enabled { get; set; } = true;

    /// <summary>主窗口同步过来的“每站点放行”域名；元素隐藏注入也据此跳过，让临时放行对网络拦截与元素隐藏同时生效。</summary>
    public static List<string> UserExceptions { get; set; } = new();

    // 记录每个 CoreWebView2 上一次注册的元素隐藏引导脚本 ID，以便规则/放行名单变化时先移除旧脚本再注册最新的。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Chaoguang.Desktop.Cef.CoreWebView2, string> hidingScriptIds = new();

    /// <summary>
    /// 为某个 CoreWebView2 注册（或用最新规则重新注册）元素隐藏引导脚本。
    /// AddScriptToExecuteOnDocumentCreatedAsync 只对后续新文档生效；如需立即作用于当前文档，调用方应再 ExecuteScriptAsync(BuildHidingBootstrap())。
    /// </summary>
    public static async Task RegisterHidingScriptAsync(Chaoguang.Desktop.Cef.CoreWebView2 core)
    {
        if (core == null) return;
        try
        {
            if (hidingScriptIds.TryGetValue(core, out var oldId) && !string.IsNullOrEmpty(oldId))
            {
                try { core.RemoveScriptToExecuteOnDocumentCreated(oldId); } catch { }
                hidingScriptIds.Remove(core);
            }
            string id = await core.AddScriptToExecuteOnDocumentCreatedAsync(BuildHidingBootstrap());
            if (!string.IsNullOrEmpty(id))
            {
                try { hidingScriptIds.Add(core, id); }
                catch { /* 极端并发下已存在则忽略 */ }
            }
        }
        catch (Exception ex) { AppLog.Write("ADBLOCK", "注册元素隐藏脚本失败：" + ex.Message); }
    }

    /// <summary>测试或自定义安装时可覆盖数据文件路径。</summary>
    public static string PathOverride { get; set; }

    private static readonly HashSet<string> AdHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "doubleclick.net", "googlesyndication.com", "googleadservices.com", "google-analytics.com",
        "googletagmanager.com", "googletagservices.com", "adservice.google.com", "pagead2.googlesyndication.com",
        "adnxs.com", "adsrvr.org", "rubiconproject.com", "pubmatic.com", "criteo.com", "criteo.net",
        "scorecardresearch.com", "quantserve.com", "taboola.com", "outbrain.com", "moatads.com",
        "advertising.com", "adcolony.com", "applovin.com", "chartbeat.com", "hotjar.com",
        "ads.yahoo.com", "analytics.yahoo.com", "bidswitch.net", "casalemedia.com", "contextweb.com",
        "demdex.net", "everesttech.net", "exelator.com", "mathtag.com", "media.net", "mookie1.com",
        "rlcdn.com", "sitescout.com", "smartadserver.com", "spotxchange.com", "tapad.com", "tremorhub.com",
        "turn.com", "yieldmo.com", "zemanta.com", "adform.net", "adroll.com", "bat.bing.com",
        "clarity.ms", "amazon-adsystem.com", "adsterra.com", "popads.net", "propellerads.com"
    };

    private static readonly HashSet<string> TrackerHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "facebook.net", "connect.facebook.net", "analytics.tiktok.com",
        "ads-twitter.com", "static.ads-twitter.com", "analytics.twitter.com", "sc-static.net",
        "branch.io", "appsflyer.com", "adjust.com", "kochava.com", "segment.io", "segment.com",
        "mixpanel.com", "amplitude.com", "fullstory.com", "mouseflow.com", "inspectlet.com",
        "newrelic.com", "nr-data.net", "sentry.io", "bugsnag.com", "loggly.com", "heapanalytics.com"
    };

    private static readonly string[] AdPathMarkers =
    {
        "/ads/", "/adserver", "/advert", "/banner/", "/popunder", "/prebid", "/gampad",
        "/pagead/", "/adsbygoogle", "doubleclick", "googlesyndication", "/track?", "/pixel?", "/beacon?"
    };

    public sealed class BlockRecord { public string Host { get; set; } public string Url { get; set; } public string Kind { get; set; } public DateTime At { get; set; } }

    private static readonly object Gate = new();
    private static readonly List<BlockRecord> Recent = new();

    public static IReadOnlyList<BlockRecord> RecentBlocks
    {
        get { lock (Gate) return Recent.ToList(); }
    }

    public static void ClearRecent()
    {
        lock (Gate) Recent.Clear();
    }

    /// <summary>仅判断主机是否属于已知跟踪器，供 DNR 拦截统计复用。</summary>
    public static bool IsTracker(Uri uri)
    {
        if (uri == null) return false;
        string host = uri.Host ?? "";
        foreach (var t in TrackerHosts)
            if (host.Equals(t, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + t, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>判断请求是否应被拦截；命中时返回 true 并区分广告/跟踪器。</summary>
    public static bool ShouldBlock(Uri uri, out bool tracker)
    {
        tracker = false;
        if (!Enabled || uri == null || (uri.Scheme != "http" && uri.Scheme != "https")) return false;
        EnsureLoaded();
        string host = uri.Host ?? "";
        string lower = (uri.AbsoluteUri ?? "").ToLowerInvariant();
        // 用户自定义例外（@@）优先于内置拦截，显式放行。
        try { if (CustomExceptionMatches(host, lower)) return false; } catch { }
        tracker = IsTracker(uri);
        if (tracker) return true;
        foreach (var h in AdHosts)
        {
            if (host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var marker in AdPathMarkers)
            if (lower.Contains(marker)) return true;
        // 用户自定义拦截规则（||域名^ 与简单 URL 子串）。
        try { if (CustomBlockMatches(host, lower)) return true; } catch { }
        return false;
    }

    public static void Record(Uri uri, bool tracker)
    {
        ProtectionStats.Increment(tracker ? ProtectionStats.Kind.Tracker : ProtectionStats.Kind.Ad);
        if (Environment.GetEnvironmentVariable("CHAOGUANG_TRACE") == "1")
            AppLog.Write("ADBLOCK", "阻止" + (tracker ? "跟踪器" : "广告") + "：" + (uri?.AbsoluteUri ?? ""));
        lock (Gate)
        {
            Recent.Insert(0, new BlockRecord { Host = uri?.Host ?? "", Url = uri?.AbsoluteUri ?? "", Kind = tracker ? "跟踪器" : "广告", At = DateTime.Now });
            if (Recent.Count > 200) Recent.RemoveRange(200, Recent.Count - 200);
        }
    }

    // ================= 自定义规则（Adblock 语法子集） =================
    // 支持：||domain^ 域名拦截、@@ 例外放行、domain##选择器 与 ##选择器 元素隐藏、
    //       domain#@#选择器 取消隐藏、! 与 [ 开头的注释/头、以及简单 URL 子串规则。
    // 规则仅来自用户本地文件或手动导入，不自动订阅任何远程列表；任何解析/匹配异常都不得影响浏览。
    private const int MaxRules = 5000;
    private const int MaxSelectorLength = 300;
    private static readonly object RuleGate = new();
    private static bool rulesLoaded;
    private static string customRaw = "";
    private static readonly List<NetRule> netBlock = new();
    private static readonly List<NetRule> netException = new();
    private static readonly Dictionary<string, List<string>> hideByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> hideGeneric = new();
    private static readonly Dictionary<string, List<string>> unhideByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> unhideGeneric = new();

    public static string CustomRulesFile { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChaoguangHighSpeedBrowser", "adblock-rules.txt");

    private sealed class NetRule
    {
        public bool HostAnchor;
        public string Value = "";
    }

    private static void EnsureLoaded()
    {
        if (rulesLoaded) return;
        lock (RuleGate)
        {
            if (rulesLoaded) return;
            try
            {
                if (!string.IsNullOrWhiteSpace(CustomRulesFile) && File.Exists(CustomRulesFile))
                    customRaw = File.ReadAllText(CustomRulesFile);
            }
            catch { }
            try { ParseRulesLocked(customRaw); } catch { }
            rulesLoaded = true;
        }
    }

    public static string GetRulesRaw()
    {
        EnsureLoaded();
        lock (RuleGate) return customRaw ?? "";
    }

    public static int UpdateRules(string raw)
    {
        EnsureLoaded();
        lock (RuleGate)
        {
            customRaw = raw ?? "";
            ParseRulesLocked(customRaw);
            try { SaveLocked(); } catch { }
            return netBlock.Count + netException.Count
                + hideByHost.Values.Sum(v => v.Count) + hideGeneric.Count
                + unhideByHost.Values.Sum(v => v.Count) + unhideGeneric.Count;
        }
    }

    /// <summary>元素点选后追加一条 域名##选择器 规则并保存；选择器非法时返回 null。</summary>
    public static string AddCosmeticRule(string host, string selector)
    {
        EnsureLoaded();
        host = (host ?? "").Trim().ToLowerInvariant();
        selector = (selector ?? "").Trim();
        if (selector.Length == 0 || selector.Length > MaxSelectorLength) return null;
        if (selector.IndexOfAny(new[] { '<', '{', '}' }) >= 0) return null;
        string rule = (host.Length == 0 ? "" : host + "##") + selector;
        lock (RuleGate)
        {
            var lines = (customRaw ?? "").Replace("\r\n", "\n").Split('\n').ToList();
            if (!lines.Any(l => string.Equals((l ?? "").Trim(), rule, StringComparison.OrdinalIgnoreCase)))
            {
                lines.Add(rule);
                customRaw = string.Join("\n", lines);
                ParseRulesLocked(customRaw);
                try { SaveLocked(); } catch { }
            }
        }
        return rule;
    }

    private static void SaveLocked()
    {
        if (string.IsNullOrWhiteSpace(CustomRulesFile)) return;
        var dir = Path.GetDirectoryName(CustomRulesFile);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(CustomRulesFile, customRaw ?? "");
    }

    private static void ParseRulesLocked(string raw)
    {
        netBlock.Clear(); netException.Clear();
        hideByHost.Clear(); hideGeneric.Clear();
        unhideByHost.Clear(); unhideGeneric.Clear();
        if (string.IsNullOrWhiteSpace(raw)) return;

        var lines = raw.Replace("\r\n", "\n").Split('\n');
        int count = 0;
        foreach (var original in lines)
        {
            if (count >= MaxRules) break;
            var line = (original ?? "").Trim();
            if (line.Length == 0 || line.StartsWith("!") || line.StartsWith("[")) continue;

            bool isException = false;
            if (line.StartsWith("@@")) { isException = true; line = line.Substring(2).Trim(); }

            int unhideIdx = line.IndexOf("#@#", StringComparison.Ordinal);
            int hideIdx = unhideIdx >= 0 ? -1 : line.IndexOf("##", StringComparison.Ordinal);
            if (unhideIdx >= 0 || hideIdx >= 0)
            {
                bool unhide = unhideIdx >= 0;
                int idx = unhide ? unhideIdx : hideIdx;
                int markerLen = unhide ? 3 : 2;
                string domainPart = line.Substring(0, idx).Trim();
                string selector = line.Substring(idx + markerLen).Trim();
                if (selector.Length == 0 || selector.Length > MaxSelectorLength) continue;
                if (selector.IndexOfAny(new[] { '<', '{', '}' }) >= 0) continue;
                if (domainPart.Contains("~")) continue; // 含取反域名的复杂作用域暂不支持，避免误应用到全部站点

                var hosts = new List<string>();
                if (domainPart.Length > 0)
                {
                    foreach (var d in domainPart.Split(','))
                    {
                        var dh = (d ?? "").Trim().ToLowerInvariant();
                        if (dh.Length > 0) hosts.Add(dh);
                    }
                }

                if (unhide)
                {
                    if (hosts.Count == 0) unhideGeneric.Add(selector);
                    else foreach (var h in hosts) AddDict(unhideByHost, h, selector);
                }
                else
                {
                    if (hosts.Count == 0) hideGeneric.Add(selector);
                    else foreach (var h in hosts) AddDict(hideByHost, h, selector);
                }
                count++;
                continue;
            }

            int dollar = line.IndexOf('$');
            if (dollar >= 0) line = line.Substring(0, dollar).Trim();
            if (line.Length == 0) continue;

            var rule = ParseNetRule(line);
            if (rule == null) continue;
            if (isException) netException.Add(rule); else netBlock.Add(rule);
            count++;
        }
    }

    private static void AddDict(Dictionary<string, List<string>> map, string host, string selector)
    {
        if (!map.TryGetValue(host, out var list)) { list = new List<string>(); map[host] = list; }
        if (!list.Any(s => string.Equals(s, selector, StringComparison.Ordinal))) list.Add(selector);
    }

    private static NetRule ParseNetRule(string line)
    {
        var r = new NetRule();
        if (line.StartsWith("||"))
        {
            string rest = line.Substring(2);
            int end = rest.IndexOfAny(new[] { '^', '/', ':', '?' });
            string domain = (end >= 0 ? rest.Substring(0, end) : rest).Trim().ToLowerInvariant();
            if (domain.Length == 0) return null;
            r.HostAnchor = true; r.Value = domain;
            return r;
        }
        if (!line.Contains('/') && !line.Contains('*') && !line.Contains(' ') && line.Contains('.'))
        {
            r.HostAnchor = true; r.Value = line.ToLowerInvariant();
            return r;
        }
        string literal = line.TrimStart('|').Replace("*", "").ToLowerInvariant();
        if (literal.Length < 3) return null;
        r.HostAnchor = false; r.Value = literal;
        return r;
    }

    private static bool HostMatchesRule(string host, string domain) =>
        !string.IsNullOrEmpty(domain) &&
        (host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
         host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));

    private static bool NetRuleMatches(NetRule r, string host, string fullLower) =>
        r.HostAnchor ? HostMatchesRule(host, r.Value) : fullLower.Contains(r.Value);

    private static bool CustomExceptionMatches(string host, string fullLower)
    {
        foreach (var r in netException)
            if (NetRuleMatches(r, host, fullLower)) return true;
        return false;
    }

    private static bool CustomBlockMatches(string host, string fullLower)
    {
        foreach (var r in netBlock)
            if (NetRuleMatches(r, host, fullLower)) return true;
        return false;
    }

    /// <summary>生成在每个文档创建时注入的元素隐藏引导脚本；样式表对当前及后续匹配元素持续生效。</summary>
    public static string BuildHidingBootstrap()
    {
        EnsureLoaded();
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var un = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        lock (RuleGate)
        {
            map[""] = hideGeneric.ToList();
            foreach (var kv in hideByHost)
            {
                if (!map.TryGetValue(kv.Key, out var l)) { l = new List<string>(); map[kv.Key] = l; }
                l.AddRange(kv.Value);
            }
            un[""] = unhideGeneric.ToList();
            foreach (var kv in unhideByHost)
            {
                if (!un.TryGetValue(kv.Key, out var l)) { l = new List<string>(); un[kv.Key] = l; }
                l.AddRange(kv.Value);
            }
        }
        string mapJson = JsonSerializer.Serialize(map);
        var exc = (UserExceptions ?? new List<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim().ToLowerInvariant())
            .Distinct()
            .ToList();
        string unJson = JsonSerializer.Serialize(un);
        string excJson = JsonSerializer.Serialize(exc);
        return "(function(){try{"
            + "var MAP=" + mapJson + ";"
            + "var UN=" + unJson + ";"
            + "var EXC=" + excJson + ";"
            + "function apply(){"
            + "var h=(location.hostname||'').toLowerCase();"
            + "for(var ei=0;ei<EXC.length;ei++){var ed=(EXC[ei]||'').toLowerCase();if(ed&&(h===ed||h.endsWith('.'+ed))){var oldSt=document.getElementById('cg-adblock-style');if(oldSt){oldSt.textContent='';}return;}}"
            + "var sels=[];var unh={};"
            + "if(MAP['']){MAP[''].forEach(function(s){sels.push(s);});}"
            + "Object.keys(MAP).forEach(function(d){if(d&&(h===d||h.endsWith('.'+d))){MAP[d].forEach(function(s){sels.push(s);});}});"
            + "if(UN['']){UN[''].forEach(function(s){unh[s]=1;});}"
            + "Object.keys(UN).forEach(function(d){if(d&&(h===d||h.endsWith('.'+d))){UN[d].forEach(function(s){unh[s]=1;});}});"
            + "var css='';"
            + "for(var i=0;i<sels.length;i++){var s=sels[i];if(s&&!unh[s]){css+=s+'{display:none !important;}';}}"
            + "if(!css){return;}"
            + "var st=document.getElementById('cg-adblock-style');"
            + "if(!st){st=document.createElement('style');st.id='cg-adblock-style';(document.head||document.documentElement).appendChild(st);}"
            + "st.textContent=css;"
            + "}"
            + "apply();"
            + "document.addEventListener('DOMContentLoaded',apply);"
            + "window.addEventListener('load',apply);"
            + "}catch(e){}})();";
    }

    /// <summary>进入元素点选模式：高亮悬停元素，点击生成选择器并 postMessage 回宿主，Esc 取消。</summary>
    public static string BuildPickerScript()
    {
        return @"
(function(){
  if(window.__cgPickActive)return; window.__cgPickActive=true;
  var last=null;
  function cgSelector(el){
    if(!el||el.nodeType!==1)return '';
    if(el.id&&/^[A-Za-z][\w-]*$/.test(el.id))return '#'+el.id;
    var parts=[]; var cur=el; var depth=0;
    while(cur&&cur.nodeType===1&&cur!==document.documentElement&&depth<5){
      var part=cur.tagName.toLowerCase();
      if(cur.id&&/^[A-Za-z][\w-]*$/.test(cur.id)){parts.unshift('#'+cur.id);break;}
      var par=cur.parentElement;
      if(par){var idx=Array.prototype.indexOf.call(par.children,cur)+1;part+=':nth-child('+idx+')';}
      parts.unshift(part); cur=cur.parentElement; depth++;
    }
    return parts.join(' > ');
  }
  function restore(){ if(last){ try{last.style.outline=last.__cgOldOutline||'';}catch(e){} } }
  function cleanup(){ restore(); window.__cgPickActive=false;
    document.removeEventListener('mouseover',onOver,true);
    document.removeEventListener('click',onPick,true);
    document.removeEventListener('keydown',onKey,true);
  }
  function onPick(e){
    e.preventDefault(); e.stopPropagation(); try{e.stopImmediatePropagation();}catch(_){}
    var el=e.target; var sel=cgSelector(el); var host=location.hostname||'';
    cleanup();
    try{ window.chrome.webview.postMessage({__cgPick:true,host:host,selector:sel}); }catch(_){}
    return false;
  }
  function onKey(e){ if(e.key==='Escape'){ cleanup(); } }
  function onOver(e){
    var el=e.target; if(!el||el.nodeType!==1)return;
    if(last&&last!==el){ try{last.style.outline=last.__cgOldOutline||'';}catch(_){} }
    try{ el.__cgOldOutline=el.style.outline; el.style.outline='2px solid #ff5b2d9e'; last=el; }catch(_){}
  }
  document.addEventListener('mouseover',onOver,true);
  document.addEventListener('click',onPick,true);
  document.addEventListener('keydown',onKey,true);
})();";
    }
}

/// <summary>把错误报告上传到 GitHub / Gitee / GitCode 的 issue（需配置访问令牌；未配置时本地保存）。</summary>
internal static class ErrorReporter
{
    public static bool Enabled { get; set; } = true;
    public static string Source { get; set; } = "github";

    /// <summary>测试或自定义安装时可覆盖本地保存目录。</summary>
    public static string DirectoryOverride { get; set; }

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static string ReportDir => string.IsNullOrWhiteSpace(DirectoryOverride)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "error-reports")
        : DirectoryOverride;

    public static void Report(string source, string detail)
    {
        try
        {
            if (!Enabled) return;
            _ = Task.Run(() => ReportAsync(source, detail));
        }
        catch { }
    }

    private static async Task ReportAsync(string source, string detail)
    {
        string title = "[自动错误报告] " + source + " @ " + DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        string body = "### 错误来源\n" + source + "\n\n### 时间\n" + DateTime.Now.ToString("O") + "\n\n### 版本\nv" + AppInfo.Version
            + "\n\n### 详情\n```\n" + (detail ?? "(无)").Trim() + "\n```\n\n> 本报告由晁光高速浏览器自动生成。";
        try
        {
            if (Source == "gitee")
            {
                string token = Environment.GetEnvironmentVariable("CHAOGUANG_GITEE_TOKEN");
                if (string.IsNullOrWhiteSpace(token)) { SaveLocal(title, body); return; }
                var payload = JsonSerializer.Serialize(new { access_token = token, repo = "chaoguang-high-speed-browser", owner = "xll04", title, body });
                using var resp = await Client.PostAsync("https://gitee.com/api/v5/repos/xll04/chaoguang-high-speed-browser/issues",
                    new StringContent(payload, Encoding.UTF8, "application/json"));
                AppLog.Write("ERRORREPORT", "Gitee 上传状态：" + (int)resp.StatusCode);
                if (!resp.IsSuccessStatusCode) SaveLocal(title, body);
            }
            else if (Source == "gitcode")
            {
                string token = Environment.GetEnvironmentVariable("CHAOGUANG_GITCODE_TOKEN");
                if (string.IsNullOrWhiteSpace(token)) { SaveLocal(title, body); return; }
                using var request = new HttpRequestMessage(HttpMethod.Post,
                    "https://api.gitcode.com/api/v5/repos/XLL111/Chaoguang-High-speed-Browser/issues?access_token=" + Uri.EscapeDataString(token));
                request.Content = new StringContent(JsonSerializer.Serialize(new { title, body }), Encoding.UTF8, "application/json");
                using var resp = await Client.SendAsync(request);
                AppLog.Write("ERRORREPORT", "GitCode 上传状态：" + (int)resp.StatusCode);
                if (!resp.IsSuccessStatusCode) SaveLocal(title, body);
            }
            else
            {
                string token = Environment.GetEnvironmentVariable("CHAOGUANG_GITHUB_TOKEN");
                if (string.IsNullOrWhiteSpace(token)) { SaveLocal(title, body); return; }
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.github.com/repos/xllgreen/Chaoguang-High-speed-Browser/issues");
                request.Headers.TryAddWithoutValidation("User-Agent", "ChaoguangBrowser");
                request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                request.Content = new StringContent(JsonSerializer.Serialize(new { title, body }), Encoding.UTF8, "application/json");
                using var resp = await Client.SendAsync(request);
                AppLog.Write("ERRORREPORT", "GitHub 上传状态：" + (int)resp.StatusCode);
                if (!resp.IsSuccessStatusCode) SaveLocal(title, body);
            }
        }
        catch (Exception ex) { AppLog.Write("ERRORREPORT", "上传失败：" + ex.Message + "；转为本地保存。"); SaveLocal(title, body); }
    }

    private static void SaveLocal(string title, string body)
    {
        try
        {
            Directory.CreateDirectory(ReportDir);
            string path = Path.Combine(ReportDir, "report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".md");
            File.WriteAllText(path, title + Environment.NewLine + Environment.NewLine + body);
            AppLog.Write("ERRORREPORT", "已本地保存错误报告：" + path + "（未配置上传令牌或上传失败）");
        }
        catch { }
    }
}
