using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;

namespace Chaoguang.Desktop;

// ===================== 上网时长统计：按域名 / 按天，本地存储 =====================
internal sealed class UsageDay
{
    public Dictionary<string, int> Seconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> Visits { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal static class UsageStatsStore
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, UsageDay> Days = new(StringComparer.Ordinal);
    private static string dataPath;
    private static int dirtySeconds;

    internal static void Initialize(string path)
    {
        dataPath = path;
        lock (Sync)
        {
            Days.Clear();
            try
            {
                if (File.Exists(path))
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, UsageDay>>(File.ReadAllText(path));
                    if (loaded != null)
                        foreach (var kv in loaded.Where(kv => kv.Value != null && kv.Key.Length == 10))
                            Days[kv.Key] = kv.Value;
                }
            }
            catch { }
        }
    }

    internal static string TodayKey => DateTime.Now.ToString("yyyy-MM-dd");

    private static UsageDay EnsureDay(string key)
    {
        if (!Days.TryGetValue(key, out var day))
        {
            day = new UsageDay();
            Days[key] = day;
        }
        while (Days.Count > 90)
        {
            string oldest = Days.Keys.OrderBy(k => k, StringComparer.Ordinal).FirstOrDefault();
            if (oldest == null) break;
            Days.Remove(oldest);
        }
        return day;
    }

    internal static void AddSecond(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return;
        lock (Sync)
        {
            var day = EnsureDay(TodayKey);
            day.Seconds[domain] = day.Seconds.TryGetValue(domain, out int s) ? s + 1 : 1;
            dirtySeconds++;
        }
    }

    internal static void RecordVisit(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain)) return;
        lock (Sync)
        {
            var day = EnsureDay(TodayKey);
            day.Visits[domain] = day.Visits.TryGetValue(domain, out int n) ? n + 1 : 1;
            dirtySeconds++;
        }
    }

    internal static int TodaySeconds()
    {
        lock (Sync)
        {
            return Days.TryGetValue(TodayKey, out var day) ? day.Seconds.Values.Sum() : 0;
        }
    }

    internal static int DaySeconds(DateTime date)
    {
        lock (Sync)
        {
            return Days.TryGetValue(date.ToString("yyyy-MM-dd"), out var day) ? day.Seconds.Values.Sum() : 0;
        }
    }

    internal static List<KeyValuePair<string, int>> TopDomains(DateTime date, int max)
    {
        lock (Sync)
        {
            if (!Days.TryGetValue(date.ToString("yyyy-MM-dd"), out var day)) return new();
            return day.Seconds.OrderByDescending(kv => kv.Value).Take(Math.Max(1, max)).ToList();
        }
    }

    internal static int DomainVisitsToday(string domain)
    {
        lock (Sync)
        {
            if (!Days.TryGetValue(TodayKey, out var day)) return 0;
            return day.Visits.TryGetValue(domain, out int n) ? n : 0;
        }
    }

    internal static int RangeSeconds(DateTime start, DateTime endInclusive)
    {
        lock (Sync)
        {
            int total = 0;
            for (var day = start.Date; day <= endInclusive.Date; day = day.AddDays(1))
                if (Days.TryGetValue(day.ToString("yyyy-MM-dd"), out var entry)) total += entry.Seconds.Values.Sum();
            return total;
        }
    }

    internal static int ActiveDays(DateTime start, DateTime endInclusive)
    {
        lock (Sync)
        {
            int count = 0;
            for (var day = start.Date; day <= endInclusive.Date; day = day.AddDays(1))
                if (Days.TryGetValue(day.ToString("yyyy-MM-dd"), out var entry) && entry.Seconds.Values.Sum() > 0) count++;
            return count;
        }
    }

    internal static List<KeyValuePair<string, int>> TopDomainsInRange(DateTime start, DateTime endInclusive, int max)
    {
        lock (Sync)
        {
            var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var day = start.Date; day <= endInclusive.Date; day = day.AddDays(1))
                if (Days.TryGetValue(day.ToString("yyyy-MM-dd"), out var entry))
                    foreach (var kv in entry.Seconds)
                        totals[kv.Key] = totals.TryGetValue(kv.Key, out int n) ? n + kv.Value : kv.Value;
            return totals.OrderByDescending(kv => kv.Value).Take(Math.Max(1, max)).ToList();
        }
    }

    internal static async Task SaveAsync(bool force = false)
    {
        if (string.IsNullOrEmpty(dataPath)) return;
        Dictionary<string, UsageDay> snapshot;
        lock (Sync)
        {
            if (!force && dirtySeconds < 20) return;
            dirtySeconds = 0;
            snapshot = Days.ToDictionary(kv => kv.Key, kv => new UsageDay
            {
                Seconds = new Dictionary<string, int>(kv.Value.Seconds, StringComparer.OrdinalIgnoreCase),
                Visits = new Dictionary<string, int>(kv.Value.Visits, StringComparer.OrdinalIgnoreCase)
            });
        }
        try
        {
            string dir = Path.GetDirectoryName(dataPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = dataPath + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(snapshot));
            if (File.Exists(dataPath)) File.Replace(tmp, dataPath, null); else File.Move(tmp, dataPath);
        }
        catch { }
    }

    internal static void Clear()
    {
        lock (Sync) { Days.Clear(); dirtySeconds = 0; }
        _ = SaveAsync(true);
    }
}

public sealed partial class MainWindow
{
    private DispatcherQueueTimer usageTimer;
    private bool windowActive = true;
    private int usageSaveTick;
    private string usageLimitWarnedDate = "";

    private static string FormatDuration(int seconds)
    {
        if (seconds < 60) return seconds + " 秒";
        int minutes = seconds / 60;
        if (minutes < 60) return minutes + " 分钟";
        return (minutes / 60) + " 小时 " + (minutes % 60) + " 分钟";
    }

    private void StartUsageTracking()
    {
        if (privateMode) return;
        Activated += (_, args) => windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        usageTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        usageTimer.Interval = TimeSpan.FromSeconds(1);
        usageTimer.Tick += UsageTimer_Tick;
        usageTimer.Start();
    }

    private void StopUsageTracking()
    {
        try { usageTimer?.Stop(); } catch { }
        _ = UsageStatsStore.SaveAsync(true);
    }

    private static string ActiveDomain(BrowserTab tab)
    {
        string url = tab?.View?.CoreWebView2?.Source ?? tab?.Url;
        if (string.IsNullOrWhiteSpace(url) || url == "about:blank") return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https")) return null;
        return string.IsNullOrWhiteSpace(uri.Host) ? null : uri.Host;
    }

    private void UsageTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        try
        {
            if (!windowActive || privateMode || rebuildingTabStrip) return;
            var active = browserTabs.FirstOrDefault(t => ReferenceEquals(t.Item, Tabs?.SelectedItem));
            if (active == null || active.Hibernated) return;
            string domain = ActiveDomain(active);
            if (domain == null) return;
            UsageStatsStore.AddSecond(domain);
            if (++usageSaveTick >= 30)
            {
                usageSaveTick = 0;
                _ = UsageStatsStore.SaveAsync(true);
                int limit = Math.Max(0, preferences.UsageLimitMinutes);
                string today = UsageStatsStore.TodayKey;
                if (limit > 0 && usageLimitWarnedDate != today && UsageStatsStore.TodaySeconds() >= limit * 60)
                {
                    usageLimitWarnedDate = today;
                    ShowToast("今日上网时长已达 " + limit + " 分钟，注意休息。可在「上网时长统计」中调整提醒。");
                }
            }
        }
        catch { }
    }

    private FrameworkElement BuildUsageBarChart(IReadOnlyList<(string Name, string AxisLabel, int Seconds)> points, string chartTitle)
    {
        var wrap = new StackPanel { Spacing = 6 };
        wrap.Children.Add(new TextBlock { Text = chartTitle, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.85 });
        if (points.Count == 0) { wrap.Children.Add(new TextBlock { Text = "暂无统计数据。", Opacity = 0.7, FontSize = 12 }); return wrap; }
        int max = points.Max(p => p.Seconds);
        wrap.Children.Add(new TextBlock { Text = max > 0 ? "峰值：" + FormatDuration(max) : "该周期暂无访问时长", FontSize = 11, Opacity = 0.65 });

        bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
        var peakColor = dark
            ? Microsoft.UI.ColorHelper.FromArgb(255, 0x4F, 0x9B, 0xFF)
            : Microsoft.UI.ColorHelper.FromArgb(255, 0x1B, 0x5E, 0xD9);
        var barColor = dark
            ? Microsoft.UI.ColorHelper.FromArgb(255, 0x6C, 0xB2, 0xFF)
            : Microsoft.UI.ColorHelper.FromArgb(255, 0x5B, 0xA4, 0xFF);
        var guideBrush = new SolidColorBrush(dark
            ? Microsoft.UI.ColorHelper.FromArgb(255, 0x38, 0x3F, 0x4C)
            : Microsoft.UI.ColorHelper.FromArgb(255, 0xDC, 0xE3, 0xEE));

        var chart = new Grid { Height = 176, ColumnSpacing = 2 };
        chart.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        chart.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < points.Count; i++) chart.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foreach (double offset in new[] { 40.0, 80.0 })
        {
            var guide = new Border
            {
                Height = 1,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, offset),
                Background = guideBrush,
                IsHitTestVisible = false
            };
            Grid.SetColumnSpan(guide, points.Count);
            Grid.SetRow(guide, 0);
            chart.Children.Add(guide);
        }
        int labelStep = points.Count > 16 ? 5 : 1;
        var chartBars = new List<(Border Bar, double Height)>();
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            double height = max > 0 ? Math.Max(2, p.Seconds * 120.0 / max) : 2;
            var bar = new Border
            {
                Height = height,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(2, 0, 2, 0),
                CornerRadius = new CornerRadius(3, 3, 0, 0),
                Background = new SolidColorBrush(p.Seconds > 0 && p.Seconds == max ? peakColor : barColor)
            };
            bar.PointerEntered += (_, _) => { try { bar.Opacity = 0.78; } catch { } };
            bar.PointerExited += (_, _) => { try { bar.Opacity = 1.0; } catch { } };
            ToolTipService.SetToolTip(bar, p.Name + "：" + FormatDuration(p.Seconds));
            AutomationProperties.SetName(bar, p.Name + "：" + FormatDuration(p.Seconds));
            Grid.SetColumn(bar, i); Grid.SetRow(bar, 0);
            chart.Children.Add(bar);
            chartBars.Add((bar, height));

            bool showLabel = i == 0 || i == points.Count - 1 || (i + 1) % labelStep == 0;
            if (showLabel)
            {
                var label = new TextBlock
                {
                    Text = p.AxisLabel,
                    FontSize = 10,
                    Opacity = 0.65,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(label, i); Grid.SetRow(label, 1);
                chart.Children.Add(label);
            }
        }
        chart.Loaded += (_, _) =>
        {
            try
            {
                for (int i = 0; i < chartBars.Count; i++)
                {
                    var (bar, target) = chartBars[i];
                    if (target <= 2) continue;
                    bar.Height = 2;
                    var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
                    AddTimeline(sb, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                    {
                        From = 2, To = target,
                        Duration = new Duration(TimeSpan.FromMilliseconds(320)),
                        BeginTime = TimeSpan.FromMilliseconds(Math.Min(i * 20, 280)),
                        EasingFunction = new Microsoft.UI.Xaml.Media.Animation.BackEase
                        {
                            Amplitude = 0.22,
                            EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut
                        },
                        EnableDependentAnimation = true
                    }, bar, "Height");
                    sb.Begin();
                }
            }
            catch { foreach (var (bar, target) in chartBars) bar.Height = target; }
        };
        wrap.Children.Add(chart);
        return wrap;
    }

    private async Task ShowUsageStatsAsync()
    {
        string view = "今日概览";
        DateTime anchor = DateTime.Now.Date;
        var panel = new StackPanel { Spacing = 10, MinWidth = 660 };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var nav = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var contentHost = new StackPanel { Spacing = 10 };
        panel.Children.Add(tabs); panel.Children.Add(nav); panel.Children.Add(contentHost);
        string[] views = { "今日概览", "周总结", "月总结", "年总结" };

        (DateTime Start, DateTime End, string Title, string ChartTitle, string TopTitle, int Days, Func<DateTime, (string Name, string AxisLabel, int Seconds)> Point) ResolvePeriod()
        {
            if (view == "今日概览")
            {
                var start = anchor.AddDays(-6);
                return (anchor, anchor, "今日累计：" + FormatDuration(UsageStatsStore.TodaySeconds()),
                    "最近 7 天时长分布", "今日站点排行", 7,
                    d => (d.ToString("yyyy-MM-dd"), d.ToString("MM-dd"), UsageStatsStore.DaySeconds(d)));
            }
            if (view == "周总结")
            {
                int offset = anchor.DayOfWeek == DayOfWeek.Sunday ? 6 : (int)anchor.DayOfWeek - 1;
                var start = anchor.AddDays(-offset);
                var end = start.AddDays(6);
                int total = UsageStatsStore.RangeSeconds(start, end);
                int days = (end - start).Days + 1;
                string[] weekNames = { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
                return (start, end, $"周总结：{start:yyyy-MM-dd} 至 {end:MM-dd} · 总计 {FormatDuration(total)} · 日均 {FormatDuration(total / days)} · 活跃 {UsageStatsStore.ActiveDays(start, end)} 天",
                    "本周每日时长分布", "本周站点排行", days,
                    d => (d.ToString("yyyy-MM-dd") + " " + weekNames[((int)d.DayOfWeek + 6) % 7], weekNames[((int)d.DayOfWeek + 6) % 7], UsageStatsStore.DaySeconds(d)));
            }
            if (view == "月总结")
            {
                var start = new DateTime(anchor.Year, anchor.Month, 1);
                int days = DateTime.DaysInMonth(anchor.Year, anchor.Month);
                var end = start.AddDays(days - 1);
                int total = UsageStatsStore.RangeSeconds(start, end);
                return (start, end, $"月总结：{anchor:yyyy年M月} · 总计 {FormatDuration(total)} · 日均 {FormatDuration(total / days)} · 活跃 {UsageStatsStore.ActiveDays(start, end)} 天",
                    "本月每日时长分布", "本月站点排行", days,
                    d => (d.ToString("yyyy年M月d日"), d.Day.ToString(), UsageStatsStore.DaySeconds(d)));
            }
            {
                var start = new DateTime(anchor.Year, 1, 1);
                var end = new DateTime(anchor.Year, 12, 31);
                int total = UsageStatsStore.RangeSeconds(start, end);
                return (start, end, $"年总结：{anchor:yyyy年} · 总计 {FormatDuration(total)} · 月均 {FormatDuration(total / 12)} · 活跃 {UsageStatsStore.ActiveDays(start, end)} 天",
                    "本年每月时长分布", "本年站点排行", 12,
                    d => (d.ToString("yyyy年M月"), d.Month + "月", UsageStatsStore.RangeSeconds(d, d)));
            }
        }

        void Render()
        {
            tabs.Children.Clear(); nav.Children.Clear(); contentHost.Children.Clear();
            foreach (var name in views)
            {
                bool active = name == view;
                var b = new Button
                {
                    Content = name,
                    Padding = new Thickness(10, 4, 10, 4),
                    FontSize = 12,
                    Background = SelectedNavBrush(active),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(5)
                };
                AutomationProperties.SetName(b, name + "标签");
                b.Click += (_, _) => { view = name; anchor = DateTime.Now.Date; Render(); };
                tabs.Children.Add(b);
            }
            var period = ResolvePeriod();
            if (view != "今日概览")
            {
                var prev = new Button { Content = "◀ 上一周期", FontSize = 12, Padding = new Thickness(8, 3, 8, 3) };
                AutomationProperties.SetName(prev, "上一周期");
                prev.Click += (_, _) =>
                {
                    anchor = view == "周总结" ? anchor.AddDays(-7) : view == "月总结" ? anchor.AddMonths(-1) : anchor.AddYears(-1);
                    Render();
                };
                var next = new Button { Content = "下一周期 ▶", FontSize = 12, Padding = new Thickness(8, 3, 8, 3) };
                AutomationProperties.SetName(next, "下一周期");
                bool isCurrent = view == "周总结"
                    ? (anchor.AddDays(7) >= DateTime.Now.Date)
                    : view == "月总结"
                        ? (anchor.Year == DateTime.Now.Year && anchor.Month == DateTime.Now.Month)
                        : anchor.Year == DateTime.Now.Year;
                next.IsEnabled = !isCurrent;
                next.Click += (_, _) =>
                {
                    anchor = view == "周总结" ? anchor.AddDays(7) : view == "月总结" ? anchor.AddMonths(1) : anchor.AddYears(1);
                    Render();
                };
                nav.Children.Add(prev); nav.Children.Add(next);
                nav.Children.Add(new TextBlock { Text = period.Title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            }
            else
            {
                var label = new TextBlock { Text = anchor.ToString("yyyy年MM月dd日 ddd"), FontSize = 13, Opacity = 0.75 };
                AutomationProperties.SetName(label, "今日上网时长");
                nav.Children.Add(label);
            }

            var points = new List<(string Name, string AxisLabel, int Seconds)>();
            if (view == "年总结")
                for (int m = 1; m <= 12; m++) points.Add(period.Point(new DateTime(anchor.Year, m, 1)));
            else
                for (int i = 0; i < period.Days; i++) points.Add(period.Point(period.Start.AddDays(i)));
            contentHost.Children.Add(BuildUsageBarChart(points, period.ChartTitle));

            var topPanel = new StackPanel { Spacing = 4 };
            topPanel.Children.Add(new TextBlock { Text = period.TopTitle, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.85 });
            var top = view == "今日概览"
                ? UsageStatsStore.TopDomains(anchor, 10)
                : UsageStatsStore.TopDomainsInRange(period.Start, period.End, 10);
            if (top.Count == 0) topPanel.Children.Add(new TextBlock { Text = "暂无统计数据。", Opacity = 0.7, FontSize = 12 });
            foreach (var kv in top)
            {
                string detail = view == "今日概览"
                    ? " · 访问 " + UsageStatsStore.DomainVisitsToday(kv.Key) + " 次"
                    : "";
                var line = new TextBlock { Text = kv.Key + " — " + FormatDuration(kv.Value) + detail, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
                AutomationProperties.SetName(line, kv.Key + " " + FormatDuration(kv.Value));
                topPanel.Children.Add(line);
            }
            contentHost.Children.Add(topPanel);
        }

        var limitBox = new TextBox { Header = "每日上网时长提醒（分钟，0 表示关闭）", Text = preferences.UsageLimitMinutes.ToString() };
        var limitStatus = new TextBlock { FontSize = 12, Opacity = 0.7 };
        var saveLimit = new Button { Content = "保存提醒设置" };
        saveLimit.Click += async (_, _) =>
        {
            if (!int.TryParse(limitBox.Text, out int minutes) || minutes < 0 || minutes > 1440) { limitStatus.Text = "请输入 0 ~ 1440 之间的整数。"; return; }
            preferences.UsageLimitMinutes = minutes;
            usageLimitWarnedDate = "";
            await SavePreferencesAsync();
            limitStatus.Text = minutes == 0 ? "已关闭每日时长提醒。" : "已设置每日提醒阈值：" + minutes + " 分钟。";
        };
        ContentDialog dialog = null;
        var clear = new Button { Content = "清除统计数据" };
        clear.Click += (_, _) =>
        {
            dialog?.Hide();
            RunAfterDialogCloses(async () =>
            {
                var confirm = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "清除上网时长统计", Content = "确定清除全部本地上网时长与访问次数统计吗？", PrimaryButtonText = "清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
                UsageStatsStore.Clear();
                await UsageStatsStore.SaveAsync(true);
                Status.Text = "上网时长统计已清除。";
                _ = ShowUsageStatsAsync();
            });
        };
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Bottom };
        options.Children.Add(limitBox); options.Children.Add(saveLimit); options.Children.Add(clear);
        panel.Children.Add(options);
        panel.Children.Add(limitStatus);
        panel.Children.Add(new TextBlock { Text = "仅统计本机关闭前访问过的域名，数据保存在本地 usage-stats.json，不上传。", FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap });

        Render();
        dialog = MakeDialog("上网时长统计", panel, 660, 600);
        _ = dialog.ShowAsync();
    }
}
