using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace Chaoguang.Desktop;

/// <summary>应用级常量，避免服务层与 UI 层相互依赖。</summary>
internal static class AppInfo
{
    public const string Version = "3.0.0";
    public const string Codename = "lithium";
}

internal static class AppLog
{
    private static readonly string LogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "logs");

    public static string Directory => LogDir;

    private static readonly object LogSync = new();

    public static void Write(string category, string message)
    {
        lock (LogSync)
        {
            try
            {
                System.IO.Directory.CreateDirectory(LogDir);
                string file = Path.Combine(LogDir, DateTime.Now.ToString("yyyyMMdd") + ".log");
                if (File.Exists(file) && new FileInfo(file).Length > 2 * 1024 * 1024)
                {
                    try { File.Delete(file + ".1"); File.Move(file, file + ".1"); }
                    catch { try { File.Delete(file); } catch { } }
                }
                File.AppendAllText(file, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + category + "] " + message + Environment.NewLine);
            }
            catch { }
        }
    }

    public static void Exception(string source, Exception ex) =>
        Write("ERROR", source + ": " + (ex?.ToString() ?? "(null)"));
}

/// <summary>用运行标记文件检测上一次会话是否异常结束，用于启动时提示恢复页面。</summary>
internal static class CrashGuard
{
    private static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string Marker => Path.Combine(DataDir, "running.lock");

    /// <summary>开始新会话；返回 true 表示上次会话未正常结束。</summary>
    public static bool BeginSession()
    {
        bool unclean = File.Exists(Marker);
        string previous = unclean ? ReadMarker() : null;
        try { System.IO.Directory.CreateDirectory(DataDir); File.WriteAllText(Marker, DateTime.Now.ToString("O")); }
        catch { }
        AppLog.Write("SESSION", unclean ? "检测到上次会话未正常结束（上次启动：" + previous + "）" : "会话开始");
        return unclean;
    }

    public static void EndSessionClean()
    {
        try { if (File.Exists(Marker)) File.Delete(Marker); } catch { }
        AppLog.Write("SESSION", "正常退出");
    }

    private static string ReadMarker()
    {
        try { return File.ReadAllText(Marker); } catch { return "unknown"; }
    }
}

internal sealed class UpdateInfo
{
    public Version Version { get; set; }
    public string RawVersion { get; set; }
    public string Url { get; set; }
    public string Notes { get; set; }
    public string Page { get; set; }
}

/// <summary>更新源可访问，但没有可用的正式 Release（区别于网络/连接错误）。</summary>
internal sealed class UpdateNotFoundException : Exception
{
    public UpdateNotFoundException(string message) : base(message) { }
}

internal static class UpdateService
{
    // Release API：指向真实 GitHub / Gitee / GitCode 仓库。GitHub 用 /releases/latest 取最新正式版；
    // Gitee 与 GitCode 用发布列表取最新一条正式版，解析器会处理 JSON 数组。
    public const string GitHubFeed = "https://api.github.com/repos/xllgreen/Chaoguang-High-speed-Browser/releases/latest";
    public const string GiteeFeed = "https://gitee.com/api/v5/repos/xll04/chaoguang-high-speed-browser/releases?per_page=20";
    public const string GitCodeFeed = "https://api.gitcode.com/api/v5/repos/XLL111/Chaoguang-High-speed-Browser/releases?direction=desc&per_page=20";

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    private static string FeedUrl(string source)
    {
        string over = Environment.GetEnvironmentVariable("CHAOGUANG_UPDATE_FEED");
        if (!string.IsNullOrWhiteSpace(over)) return over;
        return source switch
        {
            "gitee" => GiteeFeed,
            "gitcode" => GitCodeFeed,
            _ => GitHubFeed
        };
    }

    public static async Task<UpdateInfo> CheckAsync(string source, Version current, CancellationToken token = default)
    {
        string url = FeedUrl(source);
        string json;
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            json = await File.ReadAllTextAsync(new Uri(url).LocalPath, token);
        }
        else
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", "ChaoguangBrowser/" + current);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await Client.SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            json = await response.Content.ReadAsStringAsync(token);
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            // Gitee /releases 列表返回数组（该平台没有 /releases/latest）；取最新一条正式发布。
            root = SelectLatestRelease(root);
        }

        string tag = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()
            : root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (string.IsNullOrWhiteSpace(tag))
            throw new UpdateNotFoundException("该更新源暂无公开的正式版本（Release），或版本信息缺失。");

        string feedUrl = url;
        string download = SelectBestAssetDownload(root);
        if (string.IsNullOrWhiteSpace(download))
        {
            // 简单/自测 feed 直接在根级 url 给安装包；但真实 GitHub/Gitee 的根 url 是 Release 的 API/网页地址，
            // 不能当作安装包下载（否则会下到一段 JSON/HTML），所以仅在它确实是直链包时才回退使用。
            string rootUrl = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (!string.IsNullOrWhiteSpace(rootUrl) && IsDirectPackageUrl(rootUrl))
                download = rootUrl;
        }

        string notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()
            : root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString() : "";
        string page = root.TryGetProperty("page", out var pg) && pg.ValueKind == JsonValueKind.String ? pg.GetString()
            : root.TryGetProperty("html_url", out var hu) && hu.ValueKind == JsonValueKind.String ? hu.GetString() : "";
        if (string.IsNullOrWhiteSpace(page)) page = DeriveReleasesPage(feedUrl);

        return new UpdateInfo { Version = ParseVersion(tag), RawVersion = tag, Url = download, Notes = notes, Page = page };
    }

    /// <summary>从发布列表数组中挑出最新一条：优先最新正式版（非草稿/非预发布），其次最新预发布；空数组抛“暂无 Release”。</summary>
    private static JsonElement SelectLatestRelease(JsonElement array)
    {
        JsonElement firstStable = default;
        JsonElement firstNonDraft = default;
        bool hasStable = false, hasNonDraft = false;
        foreach (var rel in array.EnumerateArray())
        {
            if (rel.ValueKind != JsonValueKind.Object) continue;
            bool draft = rel.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True;
            bool prerelease = rel.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
            if (rel.TryGetProperty("release_status", out var st) && st.ValueKind == JsonValueKind.String)
            {
                string status = st.GetString() ?? "";
                if (status.Equals("draft", StringComparison.OrdinalIgnoreCase)) draft = true;
                if (status.Equals("pre_release", StringComparison.OrdinalIgnoreCase) ||
                    status.Equals("prerelease", StringComparison.OrdinalIgnoreCase)) prerelease = true;
            }
            if (draft) continue;
            if (!hasNonDraft) { firstNonDraft = rel; hasNonDraft = true; }
            if (!prerelease && !hasStable) { firstStable = rel; hasStable = true; }
        }
        if (hasStable) return firstStable;
        if (hasNonDraft) return firstNonDraft;
        throw new UpdateNotFoundException("该更新源暂无公开的正式版本（Release）。");
    }

    /// <summary>在 release 的 assets 中挑选最像 Windows 安装包/压缩包的直链；没有可用二进制时返回 null。</summary>
    private static string SelectBestAssetDownload(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        string bestUrl = null;
        int bestScore = 0;
        foreach (var asset in assets.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : "";
            string browser = asset.TryGetProperty("browser_download_url", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            string apiUrl = asset.TryGetProperty("url", out var au) && au.ValueKind == JsonValueKind.String ? au.GetString() : null;

            string chosen = null;
            // browser_download_url 是平台给出的正式下载直链，直接信任（仅校验协议）。
            if (!string.IsNullOrWhiteSpace(browser) && IsSupportedDownloadScheme(browser))
                chosen = browser;
            else if (!string.IsNullOrWhiteSpace(apiUrl) && IsDirectPackageUrl(apiUrl))
                chosen = apiUrl;
            if (chosen == null) continue;

            int score = ScoreAsset(name, chosen);
            if (score > bestScore) { bestScore = score; bestUrl = chosen; }
        }
        return bestScore > 0 ? bestUrl : null;
    }

    private static bool IsSupportedDownloadScheme(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == "http" || uri.Scheme == "https" || uri.Scheme == "file");

    private static readonly HashSet<string> PackageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle",
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".xz",
        ".deb", ".rpm", ".dmg", ".pkg", ".bin", ".iso", ".run", ".appimage", ".snap", ".nupkg", ".msu"
    };

    /// <summary>判断一个 URL 是否为“可直接下载的安装包/压缩包”，用于根级 url 回退；会排除 API 地址、网页和无扩展名资源。</summary>
    private static bool IsDirectPackageUrl(string value)
    {
        if (!IsSupportedDownloadScheme(value)) return false;
        var uri = new Uri(value);
        if (uri.Scheme == "file") return true;
        if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("api.gitcode.com", StringComparison.OrdinalIgnoreCase)) return false;
        if ((uri.AbsolutePath ?? "").Contains("/api/v5/", StringComparison.OrdinalIgnoreCase)) return false;
        string ext = System.IO.Path.GetExtension(uri.AbsolutePath ?? "");
        return !string.IsNullOrWhiteSpace(ext) && PackageExtensions.Contains(ext);
    }

    /// <summary>按文件名/URL 给资产打分：安装程序与 Windows 包优先，校验和/符号/元数据等降权。</summary>
    private static int ScoreAsset(string name, string url)
    {
        string s = ((name ?? "") + " " + (url ?? "")).ToLowerInvariant();
        if (s.Contains(".pdb") || s.Contains(".sha256") || s.Contains(".sha1") || s.Contains(".asc") ||
            s.Contains(".blockmap") || s.Contains("latest.yml") || s.Contains(".yaml") || s.Contains(".yml") ||
            s.Contains("checksum") || s.Contains("symbols") || s.Contains(".txt") || s.Contains(".json"))
            return -200;

        int score;
        if (s.Contains(".msi")) score = 110;
        else if (s.Contains(".exe")) score = 100;
        else if (s.Contains(".msix") || s.Contains(".appx")) score = 90;
        else if (s.Contains(".zip")) score = 70;
        else if (s.Contains(".7z") || s.Contains(".rar") || s.Contains(".tar") || s.Contains(".gz")) score = 45;
        else if (s.Contains(".deb") || s.Contains(".rpm") || s.Contains(".dmg") || s.Contains(".pkg") ||
                 s.Contains(".appimage") || s.Contains(".run") || s.Contains(".bin") || s.Contains(".iso")) score = 40;
        else score = 10;

        if (s.Contains("win") || s.Contains("x64") || s.Contains("x86") || s.Contains("setup") ||
            s.Contains("install") || s.Contains("chaoguang") || s.Contains("browser"))
            score += 10;
        return score;
    }

    /// <summary>release 未给 html_url/page 时，按 feed 地址推导仓库的发布列表页（保证是有效网页，不猜具体 tag 路径）。</summary>
    private static string DeriveReleasesPage(string feedUrl)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(feedUrl) || !Uri.TryCreate(feedUrl, UriKind.Absolute, out var feed)) return "";
            string host = feed.Host ?? "";
            string path = feed.AbsolutePath ?? "";
            if (host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
            {
                var seg = path.Trim('/').Split('/');
                if (seg.Length >= 3 && seg[0] == "repos")
                    return "https://github.com/" + seg[1] + "/" + seg[2] + "/releases";
            }
            else if (host.Equals("api.gitcode.com", StringComparison.OrdinalIgnoreCase))
            {
                int idx = path.IndexOf("/repos/", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var rest = path.Substring(idx + "/repos/".Length).Trim('/').Split('/');
                    if (rest.Length >= 2)
                        return "https://gitcode.com/" + rest[0] + "/" + rest[1] + "/releases";
                }
            }
            else if (host.Contains("gitee.com", StringComparison.OrdinalIgnoreCase) ||
                     path.Contains("/api/v5/", StringComparison.OrdinalIgnoreCase))
            {
                int idx = path.IndexOf("/repos/", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    var rest = path.Substring(idx + "/repos/".Length).Trim('/').Split('/');
                    if (rest.Length >= 2)
                        return "https://gitee.com/" + rest[0] + "/" + rest[1] + "/releases";
                }
            }
        }
        catch { }
        return "";
    }

    /// <summary>只有 exe/msi 这类可自动运行的安装包才走“倒计时→启动安装→退出”；zip 等仅下载后打开目录。</summary>
    public static bool IsAutoInstallable(string path)
    {
        string ext = System.IO.Path.GetExtension(path ?? "").ToLowerInvariant();
        return ext == ".exe" || ext == ".msi";
    }

    public static Version ParseVersion(string tag)
    {
        string clean = (tag ?? "").Trim().TrimStart('v', 'V');
        int cut = clean.IndexOfAny(new[] { '-', '+', ' ' });
        if (cut > 0) clean = clean[..cut];
        if (Version.TryParse(clean, out var version)) return version;
        string[] parts = clean.Split('.');
        int a = parts.Length > 0 && int.TryParse(parts[0], out var pa) ? pa : 0;
        int b = parts.Length > 1 && int.TryParse(parts[1], out var pb) ? pb : 0;
        int c = parts.Length > 2 && int.TryParse(parts[2], out var pc) ? pc : 0;
        return new Version(a, b, c);
    }

    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double> progress, CancellationToken token)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "Updates");
        System.IO.Directory.CreateDirectory(dir);
        string extension = ".exe";
        try { extension = Path.GetExtension(new Uri(info.Url).AbsolutePath); } catch { }
        if (string.IsNullOrWhiteSpace(extension)) extension = ".exe";
        string target = Path.Combine(dir, "chaoguang-" + info.RawVersion.TrimStart('v', 'V') + extension);

        if (info.Url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(new Uri(info.Url).LocalPath, target, true);
            progress?.Report(1);
            return target;
        }

        using var response = await Client.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? -1;
        long read = 0;
        using var source = await response.Content.ReadAsStreamAsync(token);
        using var destination = File.Create(target);
        byte[] buffer = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(buffer, token)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, count), token);
            read += count;
            if (total > 0) progress?.Report((double)read / total);
        }
        return target;
    }

    public static bool DryRun => string.Equals(Environment.GetEnvironmentVariable("CHAOGUANG_UPDATE_NOINSTALL"), "1", StringComparison.Ordinal);

    public static void LaunchInstaller(string path)
    {
        if (DryRun) { AppLog.Write("UPDATE", "已下载更新包（演练模式，未安装）：" + path); return; }
        ProcessStartInfo start = Path.GetExtension(path).Equals(".msi", StringComparison.OrdinalIgnoreCase)
            ? new ProcessStartInfo("msiexec.exe", "/i \"" + path + "\"") { UseShellExecute = true }
            : new ProcessStartInfo(path) { UseShellExecute = true };
        Process.Start(start);
    }
}
