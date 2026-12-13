using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Edge18.Desktop;

/// <summary>内置广告/跟踪器拦截器（基于 WebView2 资源请求过滤，非第三方扩展）。</summary>
internal static class AdBlocker
{
    public static bool Enabled { get; set; } = true;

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

    /// <summary>判断请求是否应被拦截；命中时返回 true 并区分广告/跟踪器。</summary>
    public static bool ShouldBlock(Uri uri, out bool tracker)
    {
        tracker = false;
        if (!Enabled || uri == null || (uri.Scheme != "http" && uri.Scheme != "https")) return false;
        string host = uri.Host ?? "";
        string full = uri.AbsoluteUri;
        foreach (var t in TrackerHosts)
        {
            if (host.Equals(t, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + t, StringComparison.OrdinalIgnoreCase))
            { tracker = true; return true; }
        }
        foreach (var h in AdHosts)
        {
            if (host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        string lower = full.ToLowerInvariant();
        foreach (var marker in AdPathMarkers)
            if (lower.Contains(marker)) return true;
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
}

/// <summary>把错误报告上传到 GitHub / Gitee 的 issue（需配置访问令牌；未配置时本地保存）。</summary>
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
