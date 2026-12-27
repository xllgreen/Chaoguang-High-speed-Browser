using Chaoguang.Desktop;

string tempRoot = Path.Combine(Path.GetTempPath(), "cg-privacy-selftest-" + Guid.NewGuid().ToString("N"));
ProtectionStats.PathOverride = Path.Combine(tempRoot, "protection-stats.json");
AdBlocker.PathOverride = Path.Combine(tempRoot, "blocked-ads.json");
ErrorReporter.DirectoryOverride = Path.Combine(tempRoot, "error-reports");
ErrorReporter.Enabled = false;

int passed = 0, failed = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS : " + name + (detail.Length > 0 ? " : " + detail : "")); }
    else { failed++; Console.WriteLine("FAIL : " + name + (detail.Length > 0 ? " : " + detail : "")); }
}

try
{
    // ---- 广告识别 ----
    AdBlocker.Enabled = true;
    Check("block-doubleclick", AdBlocker.ShouldBlock(new Uri("https://ad.doubleclick.net/path/x.js"), out var t1) && !t1);
    Check("block-googlesyndication", AdBlocker.ShouldBlock(new Uri("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js"), out _));
    Check("block-subdomain-host", AdBlocker.ShouldBlock(new Uri("https://cdn.adnxs.com/foo"), out _));
    Check("tracker-facebook", AdBlocker.ShouldBlock(new Uri("https://connect.facebook.net/en_US/fbevents.js"), out var t2) && t2);
    Check("tracker-mixpanel", AdBlocker.ShouldBlock(new Uri("https://api.mixpanel.com/track"), out var t3) && t3);
    Check("path-marker-ad", AdBlocker.ShouldBlock(new Uri("https://news.example.com/ads/banner.png"), out _));
    Check("allow-normal-page", !AdBlocker.ShouldBlock(new Uri("https://www.baidu.com/s?wd=hello"), out _));
    Check("allow-https-basic", !AdBlocker.ShouldBlock(new Uri("https://example.com/index.html"), out _));
    Check("ignore-non-http", !AdBlocker.ShouldBlock(new Uri("chrome-extension://abc/newtab.html"), out _));
    Check("ignore-null", !AdBlocker.ShouldBlock(null, out _));

    AdBlocker.Enabled = false;
    Check("disabled-blocks-nothing", !AdBlocker.ShouldBlock(new Uri("https://ad.doubleclick.net/x"), out _));
    AdBlocker.Enabled = true;

    // ---- 保护报告计数 + 最近记录 ----
    AdBlocker.ClearRecent();
    long ads0 = ProtectionStats.Ads, tr0 = ProtectionStats.Trackers;
    AdBlocker.Record(new Uri("https://ad.doubleclick.net/a.js"), false);
    AdBlocker.Record(new Uri("https://pagead2.googlesyndication.com/pagead/b.js"), false);
    AdBlocker.Record(new Uri("https://connect.facebook.net/c.js"), true);
    ProtectionStats.Increment(ProtectionStats.Kind.Warning);
    Check("stats-ads", ProtectionStats.Ads == ads0 + 2, ProtectionStats.Ads.ToString());
    Check("stats-trackers", ProtectionStats.Trackers == tr0 + 1, ProtectionStats.Trackers.ToString());
    Check("stats-warnings", ProtectionStats.Warnings >= 1, ProtectionStats.Warnings.ToString());
    Check("recent-count", AdBlocker.RecentBlocks.Count == 3, AdBlocker.RecentBlocks.Count.ToString());
    Check("recent-newest-first", AdBlocker.RecentBlocks[0].Host.Contains("facebook"), AdBlocker.RecentBlocks[0].Host);
    Check("recent-kind-label", AdBlocker.RecentBlocks[0].Kind == "跟踪器" && AdBlocker.RecentBlocks[1].Kind == "广告");
    AdBlocker.ClearRecent();
    Check("recent-cleared", AdBlocker.RecentBlocks.Count == 0);
    Check("stats-survive-clear", ProtectionStats.Ads == ads0 + 2);

    // 统计持久化文件
    Check("stats-file-written", File.Exists(ProtectionStats.PathOverride));

    // ---- 错误报告本地保存 ----
    string reportDir = ErrorReporter.DirectoryOverride;
    ErrorReporter.Enabled = true;
    ErrorReporter.Source = "github"; // 无令牌 -> 本地保存
    ErrorReporter.Report("SelfTest", "boom\nstack trace line");
    var deadline = DateTime.UtcNow.AddSeconds(10);
    string[] files = Array.Empty<string>();
    while (DateTime.UtcNow < deadline)
    {
        if (Directory.Exists(reportDir)) files = Directory.GetFiles(reportDir, "*.md");
        if (files.Length > 0) break;
        Thread.Sleep(150);
    }
    Check("error-report-saved", files.Length == 1, files.Length.ToString());
    if (files.Length == 1)
    {
        string text = File.ReadAllText(files[0]);
        Check("error-report-has-detail", text.Contains("boom") && text.Contains("v" + AppInfo.Version));
    }
}
catch (Exception ex)
{
    failed++;
    Console.WriteLine("FAIL : unexpected-exception : " + ex);
}
finally
{
    try { Directory.Delete(tempRoot, true); } catch { }
}

Console.WriteLine("SUMMARY: " + passed + " passed, " + failed + " failed");
return failed == 0 ? 0 : 1;
