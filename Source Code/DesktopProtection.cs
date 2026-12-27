using System.Text.Json;

namespace Chaoguang.Desktop;

/// <summary>保护报告统计（已阻止广告/跟踪器/警告页面）。独立于 UI，便于测试。</summary>
internal static class ProtectionStats
{
    public enum Kind { Ad, Tracker, Warning }
    private static readonly object Gate = new();
    private static long ads, trackers, warnings;
    private static bool loaded;

    /// <summary>测试或自定义安装时可覆盖数据文件路径。</summary>
    public static string PathOverride { get; set; }

    private static string DataPath => string.IsNullOrWhiteSpace(PathOverride)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "protection-stats.json")
        : PathOverride;

    private static void EnsureLoaded()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            if (!File.Exists(DataPath)) return;
            var snapshot = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(DataPath));
            if (snapshot != null) { ads = snapshot.Ads; trackers = snapshot.Trackers; warnings = snapshot.Warnings; }
        }
        catch { }
    }

    public static long Ads { get { lock (Gate) { EnsureLoaded(); return ads; } } }
    public static long Trackers { get { lock (Gate) { EnsureLoaded(); return trackers; } } }
    public static long Warnings { get { lock (Gate) { EnsureLoaded(); return warnings; } } }

    public static void Increment(Kind kind, long by = 1)
    {
        lock (Gate)
        {
            EnsureLoaded();
            switch (kind) { case Kind.Ad: ads += by; break; case Kind.Tracker: trackers += by; break; default: warnings += by; break; }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(DataPath));
                File.WriteAllText(DataPath, JsonSerializer.Serialize(new Snapshot { Ads = ads, Trackers = trackers, Warnings = warnings }));
            }
            catch { }
        }
    }

    private sealed class Snapshot { public long Ads { get; set; } public long Trackers { get; set; } public long Warnings { get; set; } }
}
