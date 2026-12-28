// 将 CEF 扩展引擎与现有扩展偏好设置（启用、站点访问范围、固定、CRX 目录）桥接起来。
using Chaoguang.Desktop.Cef;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Chaoguang.Desktop;

public sealed partial class MainWindow
{
    internal Chaoguang.Desktop.Cef.CefWebView ActiveCefView => activeCefView ?? Browser;

    // CEF IO 线程会频繁读取扩展清单与站点授权，而 preferences 由 UI 线程修改；
    // 统一通过不可变快照读取，避免跨线程遍历 List/Dictionary 造成崩溃或扩展随机失效。
    private volatile IReadOnlyList<CefExtensionDescriptor> cefDescriptorSnapshot = System.Array.Empty<CefExtensionDescriptor>();
    private volatile Dictionary<string, string> extensionSiteAccessSnapshot = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, string> extensionAllowedHostsSnapshot = new(StringComparer.OrdinalIgnoreCase);
    private volatile HashSet<string> clickGrantSnapshot = new(StringComparer.Ordinal);

    internal void RefreshCefExtensionSnapshots()
    {
        try
        {
            cefDescriptorSnapshot = (preferences.ExtensionRecords ?? new List<ExtensionRecord>())
                .Where(r => !string.IsNullOrWhiteSpace(r.Folder) && File.Exists(Path.Combine(r.Folder, "manifest.json")))
                .Select(r => new CefExtensionDescriptor
                {
                    Id = r.Id,
                    Name = r.Name,
                    Folder = r.Folder,
                    Enabled = r.Enabled,
                    BuiltIn = r.BuiltIn,
                    NewTabPage = r.NewTabPage
                }).ToList();
            extensionSiteAccessSnapshot = preferences.ExtensionSiteAccess != null
                ? new Dictionary<string, string>(preferences.ExtensionSiteAccess, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            extensionAllowedHostsSnapshot = preferences.ExtensionAllowedHosts != null
                ? new Dictionary<string, string>(preferences.ExtensionAllowedHosts, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            lock (tempClickGrantsSync)
                clickGrantSnapshot = new HashSet<string>(tempClickGrantedExtensions, StringComparer.Ordinal);
            CefExtensionEngine.InvalidateDocumentScripts();
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "刷新扩展快照失败：" + ex.Message); }
    }

    internal IReadOnlyList<CefExtensionDescriptor> GetCefExtensionDescriptors() => cefDescriptorSnapshot;

    internal bool IsCefExtensionAllowedOnSite(string id, string url)
    {
        try
        {
            // 扩展自身页面与桥消息是同源可信上下文，不受当前标签站点范围限制。
            if (!string.IsNullOrEmpty(url) &&
                (url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ||
                 url.StartsWith(CefExtensionEngine.VirtualOrigin + "/", StringComparison.OrdinalIgnoreCase) ||
                 url.Contains("__cg_msg", StringComparison.OrdinalIgnoreCase)))
                return true;
            string mode = ExtensionAccessMode(id);
            string currentDomain = GetMainDomain(url ?? Browser?.CoreWebView2?.Source ?? "");
            if (mode == "all" || string.IsNullOrEmpty(currentDomain)) return true;
            string allowed = ExtensionAllowedDomain(id);
            if (!string.Equals(currentDomain, allowed, System.StringComparison.OrdinalIgnoreCase)) return false;
            if (mode == "click" && !clickGrantSnapshot.Contains(id + "|" + currentDomain)) return false;
            return true;
        }
        catch { return false; }
    }

    internal object[] GetCefTabInfos()
    {
        try
        {
            // 此方法可能从 CEF IO 线程调用，禁止访问 Tabs.SelectedItem 等 XAML 属性。
            var active = activeCefView;
            return browserTabs.Select((tab, index) => (object)new Dictionary<string, object>
            {
                ["id"] = index,
                ["index"] = index,
                // 只读 UI 线程维护的缓存字段，避免从 CEF IO 线程跨线程访问 V8 / XAML 对象。
                ["url"] = tab.Url ?? "",
                ["title"] = tab.Title ?? "",
                ["active"] = active != null && ReferenceEquals(active, tab.View),
                ["pinned"] = tab.Pinned,
                ["highlighted"] = active != null && ReferenceEquals(active, tab.View)
            }).ToArray();
        }
        catch { return System.Array.Empty<object>(); }
    }

    internal async Task SetCefExtensionEnabledAsync(string id, bool enabled)
    {
        var record = preferences.ExtensionRecords?.FirstOrDefault(r => r.Id == id);
        if (record != null) record.Enabled = enabled;
        CefExtensionEngine.Invalidate();
        CefExtensionRuntime.SyncBackground(CefExtensionEngine.Find(id));
        await SavePreferencesAsync();
        await RefreshExtensionUiAsync();
    }

    internal async Task RemoveCefExtensionAsync(string id)
    {
        var record = preferences.ExtensionRecords?.FirstOrDefault(r => r.Id == id);
        preferences.PinnedExtensions?.Remove(id);
        preferences.ExtensionSiteAccess?.Remove(id);
        preferences.ExtensionAllowedHosts?.Remove(id);
        preferences.ExtensionRecords?.RemoveAll(r => r.Id == id);
        if (preferences.NewTabOverrideId == id)
        {
            preferences.NewTabOverrideId = null;
            if (preferences.NewTabMode == "extension") preferences.NewTabMode = "homepage";
        }
        if (record?.Folder != null &&
            (record.Folder.StartsWith(Path.Combine(appDataPath, "Extensions") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
             record.Folder.StartsWith(Path.Combine(appDataPath, "BuiltInExtensions") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            try { Directory.Delete(record.Folder, true); } catch { }
        CefExtensionEngine.Invalidate();
        CefExtensionRuntime.StopBackground(id);
        await SavePreferencesAsync();
        await RefreshExtensionUiAsync();
    }

    internal async Task<CefExtensionInfo> RegisterCefExtensionFolderAsync(string folder)
    {
        string manifestPath = Path.Combine(folder, "manifest.json");
        if (!File.Exists(manifestPath)) return null;
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        var root = doc.RootElement;
        string name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : Path.GetFileName(folder);
        string version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        string newTabPage = ReadNewTabOverride(root);
        // 稳定 ID：取目录名哈希，避免每次加载变化导致站点权限与固定状态丢失。
        string id = SuffixHash(Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? name);
        preferences.ExtensionRecords ??= new List<ExtensionRecord>();
        preferences.ExtensionRecords.RemoveAll(r => string.Equals(r.Folder, folder, StringComparison.OrdinalIgnoreCase) || r.Id == id);
        preferences.ExtensionRecords.Add(new ExtensionRecord
        {
            Id = id,
            Name = name,
            Version = version,
            Folder = folder,
            NewTabPage = newTabPage,
            Enabled = true
        });
        // Edge 行为：新安装的扩展默认固定到工具栏，用户可直接点击调出 popup。
        preferences.PinnedExtensions ??= new List<string>();
        if (!preferences.PinnedExtensions.Contains(id)) preferences.PinnedExtensions.Add(id);
        CefExtensionEngine.Invalidate();
        await SavePreferencesAsync();
        await RefreshExtensionUiAsync();
        var found = CefExtensionEngine.Find(id);
        if (found != null) CefExtensionRuntime.SyncBackground(found);
        AppLog.Write("CEF-EXT", "注册扩展 " + name + " id=" + id + " 目录=" + folder + " 结果=" + (found == null ? "未找到" : "成功"));
        return found;
    }

    private readonly Dictionary<string, FrameworkElement> extensionNotifications = new();

    internal void ApplyExtensionActionBadge(Button button, string fallbackTitle, CefExtensionRuntime.CefExtensionActionState state)
    {
        if (button == null) return;
        string title = string.IsNullOrWhiteSpace(state?.Title) ? fallbackTitle : state.Title;
        string extId = button.Tag as string ?? "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, title);
        var extInfo = CefExtensionEngine.Find(extId);
        bool hasPopup = extInfo != null && !string.IsNullOrWhiteSpace(extInfo.PopupPage);
        ToolTipService.SetToolTip(button, title + "\n" + extId + "\n" + (hasPopup ? "左键：显示扩展浮层" : "左键：在页面中显示扩展卡牌/面板") + "　右键：网站访问权限与选项");
        UIElement icon;
        if (button.Content is Grid existing && existing.Children.Count > 0)
        {
            icon = existing.Children[0];
            existing.Children.RemoveAt(0);
        }
        else if (button.Content is Image)
        {
            icon = (Image)button.Content;
            button.Content = null;
        }
        else icon = new FontIcon { Glyph = "\uE7B8", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15 };
        if (string.IsNullOrWhiteSpace(state?.BadgeText))
        {
            button.Content = icon;
            return;
        }
        var grid = new Grid();
        grid.Children.Add(icon);
        string badgeText = state.BadgeText;
        if (badgeText.Length > 3) badgeText = "99+";
        var badge = new Border
        {
            Background = new SolidColorBrush(ParseBadgeColor(state?.BadgeColor)),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(-1, 0, 0, -1),
            Padding = new Thickness(2, 0, 2, 0),
            MinWidth = 10,
            Height = 10,
            Child = new TextBlock
            {
                Text = badgeText,
                Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                FontSize = 7,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        grid.Children.Add(badge);
        button.Content = grid;
    }

    private static Windows.UI.Color ParseBadgeColor(string color)
    {
        if (!string.IsNullOrWhiteSpace(color))
        {
            string hex = color.TrimStart('#');
            try
            {
                if (hex.Length == 6 && Convert.ToUInt32(hex, 16) is uint rgb)
                    return Microsoft.UI.ColorHelper.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                if (hex.Length == 8 && Convert.ToUInt32(hex, 16) is uint argb)
                    return Microsoft.UI.ColorHelper.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            }
            catch { }
        }
        return Microsoft.UI.ColorHelper.FromArgb(255, 232, 17, 35);
    }

    private void OnCefExtensionActionStateChanged(string extId) => DispatcherQueue.TryEnqueue(() =>
    {
        try
        {
            foreach (var child in ExtensionPinnedBar.Children)
                if (child is Button button && string.Equals(button.Tag as string, extId, StringComparison.OrdinalIgnoreCase))
                {
                    var record = GetExtensionRecord(extId);
                    ApplyExtensionActionBadge(button, record?.Name ?? extId, CefExtensionRuntime.GetActionState(extId));
                }
        }
        catch (Exception ex) { AppLog.Exception("CEF-EXT/ActionState", ex); }
    });

    private void OnCefExtensionPermissionRequest(CefExtensionRuntime.CefExtensionPermissionRequest req, Action<bool> complete)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            bool allow = false;
            try
            {
                if (permissionDialogOpen) { complete(false); return; }
                permissionDialogOpen = true;
                try
                {
                    var panel = new StackPanel { Spacing = 8 };
                    panel.Children.Add(new TextBlock
                    {
                        Text = (req.ExtensionName ?? req.ExtId) + " 请求以下权限：" + string.Join("、", req.Permissions),
                        TextWrapping = TextWrapping.Wrap
                    });
                    var result = await new ContentDialog
                    {
                        XamlRoot = Tabs.XamlRoot,
                        Title = "扩展权限请求",
                        Content = panel,
                        PrimaryButtonText = "允许",
                        SecondaryButtonText = "拒绝",
                        CloseButtonText = "取消"
                    }.ShowAsync();
                    allow = result == ContentDialogResult.Primary;
                }
                finally { permissionDialogOpen = false; }
            }
            catch (Exception ex) { AppLog.Exception("CEF-EXT/PermissionPrompt", ex); }
            try { complete(allow); } catch { }
        });
    }

    private void OnCefExtensionNotificationRequested(CefExtensionRuntime.CefExtensionNotification notice)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
        try
        {
            var card = new Border
            {
                Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(245, 32, 32, 38)),
                CornerRadius = new CornerRadius(10),
                BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 96, 110, 150)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 18, 18),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                MaxWidth = 340
            };
            var stack = new StackPanel { Spacing = 4 };
            stack.Children.Add(new TextBlock { Text = notice.Title ?? "扩展通知", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) });
            if (!string.IsNullOrWhiteSpace(notice.Message))
                stack.Children.Add(new TextBlock { Text = notice.Message, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 220, 224, 235)) });
            card.Child = stack;
            card.Tapped += (_, _) =>
            {
                CefExtensionRuntime.FireNotificationClicked(notice.ExtId, notice.Id);
                OnCefExtensionNotificationCleared(notice.ExtId, notice.Id);
            };
            string key = notice.ExtId + "|" + notice.Id;
            if (extensionNotifications.TryGetValue(key, out var old) && old.Parent is Panel parent) parent.Children.Remove(old);
            Grid.SetRow(card, 3);
            RootGrid.Children.Add(card);
            extensionNotifications[key] = card;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            timer.Tick += (_, _) => { timer.Stop(); OnCefExtensionNotificationCleared(notice.ExtId, notice.Id); };
            timer.Start();
            card.Tag = timer;
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "渲染扩展通知失败：" + ex.Message); }
        });
    }

    private void OnCefExtensionNotificationCleared(string extId, string notificationId) => DispatcherQueue.TryEnqueue(() =>
    {
        try
        {
            string key = extId + "|" + notificationId;
            if (extensionNotifications.Remove(key, out var card))
            {
                (card.Tag as DispatcherTimer)?.Stop();
                if (card.Parent is Panel parent) parent.Children.Remove(card);
            }
        }
        catch (Exception ex) { AppLog.Exception("CEF-EXT/NotificationCleared", ex); }
    });

    private void OnCefExtensionOpenOptionsPageRequested(string extId) => DispatcherQueue.TryEnqueue(() =>
    {
        try
        {
            var details = ReadExtensionManifestDetails(GetExtensionRecord(extId));
            if (!string.IsNullOrWhiteSpace(details.OptionsPage)) OpenExtensionPageAt(extId, details.OptionsPage);
        }
        catch (Exception ex) { AppLog.Exception("CEF-EXT/OptionsPage", ex); }
    });

    internal void UpdateCefTab(int tabId, string url, bool? active, bool? pinned, bool? muted)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (tabId < 0 || tabId >= browserTabs.Count) return;
            var tab = browserTabs[tabId];
            if (!string.IsNullOrWhiteSpace(url))
            {
                string target = Resolve(url);
                tab.Url = target;
                tab.View?.CoreWebView2?.Navigate(target);
            }
            if (pinned.HasValue)
            {
                tab.Pinned = pinned.Value;
                try { Tabs.TabItems.Remove(tab.Item); Tabs.TabItems.Insert(tabId, tab.Item); } catch { }
            }
            if (active.HasValue && active.Value) Tabs.SelectedItem = tab.Item;
            if (muted.HasValue && tab.View != null) tab.View.CoreWebView2.IsMuted = muted.Value;
        });
    }

    internal void RemoveCefTab(int tabId) => DispatcherQueue.TryEnqueue(() =>
    {
        if (tabId < 0 || tabId >= browserTabs.Count) return;
        RequestCloseTab(browserTabs[tabId]);
    });

    internal void ReloadCefTab(int tabId) => DispatcherQueue.TryEnqueue(() =>
    {
        if (tabId < 0 || tabId >= browserTabs.Count) return;
        var core = browserTabs[tabId].View?.CoreWebView2;
        if (core != null)
        {
            if (core.Source == "about:blank") core.Navigate(Resolve(browserTabs[tabId].Url));
            else core.Reload();
        }
    });

    internal void CaptureCefTabPreview() => DispatcherQueue.TryEnqueue(() => RunScreenshot());

    // ================= 扩展常用 chrome.* API 宿主实现（browsingData / history / topSites / search / cookies） =================

    internal object[] GetExtensionHistoryItems(string query, int maxResults)
    {
        try
        {
            lock (history)
            {
                string q = (query ?? "").Trim();
                var items = history.AsEnumerable();
                if (!string.IsNullOrEmpty(q))
                    items = items.Where(h => (h.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                             (h.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase));
                return items.Take(Math.Clamp(maxResults <= 0 ? 100 : maxResults, 1, 1000))
                    .Select(h => (object)new Dictionary<string, object>
                    {
                        ["url"] = h.Url ?? "",
                        ["title"] = h.Title ?? "",
                        ["visitCount"] = 1,
                        ["lastVisitTime"] = new DateTimeOffset(h.Visited.ToUniversalTime()).ToUnixTimeMilliseconds()
                    }).ToArray();
            }
        }
        catch { return Array.Empty<object>(); }
    }

    internal object[] GetExtensionTopSites()
    {
        try
        {
            lock (history)
            {
                return history.GroupBy(h => GetMainDomain(h.Url))
                    .Where(g => !string.IsNullOrEmpty(g.Key))
                    .OrderByDescending(g => g.Count())
                    .Take(20)
                    .Select(g => (object)new Dictionary<string, object>
                    {
                        ["url"] = g.First().Url ?? "",
                        ["title"] = g.First().Title ?? g.Key
                    }).ToArray();
            }
        }
        catch { return Array.Empty<object>(); }
    }

    internal void ClearExtensionHistoryItems() => DispatcherQueue.TryEnqueue(() =>
    {
        try
        {
            lock (history) history.Clear();
            _ = SaveListAsync("history.json", history);
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "清除历史失败：" + ex.Message); }
    });

    internal void DeleteExtensionHistoryItem(string url, DateTime? since = null, DateTime? until = null) => DispatcherQueue.TryEnqueue(() =>
    {
        try
        {
            lock (history)
            {
                history.RemoveAll(h => (string.IsNullOrEmpty(url) || string.Equals(h.Url, url, StringComparison.OrdinalIgnoreCase)) &&
                    (!since.HasValue || h.Visited >= since.Value) && (!until.HasValue || h.Visited <= until.Value));
            }
            _ = SaveListAsync("history.json", history);
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "删除历史失败：" + ex.Message); }
    });

    internal void OpenExtensionSearch(string text, string disposition)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            string url = Resolve(text);
            if (string.Equals(disposition, "NEW_TAB", StringComparison.OrdinalIgnoreCase)) CreateTab(url);
            else
            {
                var core = Browser?.CoreWebView2;
                if (core != null) core.Navigate(url);
                else CreateTab(url);
            }
        });
    }

    // CefSharp 的 ICookieManager/Cookie 是绑定到 CEF UI 线程的 COM RCW，
    // 从 CEF IO 线程或 ThreadPool 直接调用会抛 RPC_E_WRONG_THREAD。
    // 统一通过 Cef.UIThreadTaskFactory 封送到 CEF UI 线程；历史与下载列表仍走 WinUI DispatcherQueue。
    private static Task<T> OnCefUiAsync<T>(Func<Task<T>> func) =>
        CefSharp.Cef.UIThreadTaskFactory.StartNew(func).Unwrap();

    private static T OnCefUi<T>(Func<T> func) =>
        CefSharp.Cef.UIThreadTaskFactory.StartNew(func).Result;

    internal async Task ClearExtensionBrowsingDataAsync(string optionsJson, string dataTypesJson)
    {
        DateTime start = DateTime.MinValue;
        DateTime end = DateTime.MaxValue;
        using (var doc = JsonDocument.Parse(optionsJson ?? "{}"))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("since", out var since))
            {
                if (since.ValueKind == JsonValueKind.Number) start = DateTimeOffset.FromUnixTimeMilliseconds(since.GetInt64()).LocalDateTime;
                else if (since.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(since.GetString(), out var sd)) start = sd.LocalDateTime;
            }
            if (root.TryGetProperty("until", out var until))
            {
                if (until.ValueKind == JsonValueKind.Number) end = DateTimeOffset.FromUnixTimeMilliseconds(until.GetInt64()).LocalDateTime;
                else if (until.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(until.GetString(), out var ud)) end = ud.LocalDateTime;
            }
        }
        var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(dataTypesJson ?? "{}"))
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.True) types.Add(p.Name);

        var kinds = CoreWebView2BrowsingDataKinds.None;
        if (types.Contains("cache") || types.Contains("cacheStorage") || types.Contains("serviceWorkers")) kinds |= CoreWebView2BrowsingDataKinds.Cache;
        if (types.Contains("cookies")) kinds |= CoreWebView2BrowsingDataKinds.Cookies;
        if (types.Contains("localStorage")) kinds |= CoreWebView2BrowsingDataKinds.LocalStorage;
        if (types.Contains("indexedDB")) kinds |= CoreWebView2BrowsingDataKinds.IndexedDb;
        if (types.Contains("fileSystems")) kinds |= CoreWebView2BrowsingDataKinds.FileSystems;
        if (types.Contains("history") || types.Contains("formData")) DeleteExtensionHistoryItem(null, start, end);
        if (types.Contains("downloads")) DispatcherQueue.TryEnqueue(() => { try { DownloadManager.ClearHistory(); } catch { } });
        if (kinds != CoreWebView2BrowsingDataKinds.None)
            await OnCefUiAsync(async () =>
            {
                await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync(kinds, start, end);
                return true;
            });
        AppLog.Write("CEF-EXT", "已按扩展请求清理浏览数据：" + string.Join(",", types));
    }

    internal object[] GetExtensionCookies(string url = null, string name = null)
    {
        try
        {
            return OnCefUi(() =>
            {
                var manager = Browser?.CoreWebView2?.CookieManager;
                if (manager == null) return Array.Empty<object>();
                Task<IReadOnlyList<CoreWebView2Cookie>> task = string.IsNullOrWhiteSpace(url)
                    ? manager.GetAllCookiesAsync()
                    : manager.GetCookiesAsync(url);
                var cookies = task.GetAwaiter().GetResult();
                return cookies.Where(c => string.IsNullOrEmpty(name) || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                    .Select(c => (object)new Dictionary<string, object>
                    {
                        ["name"] = c.Name, ["value"] = c.Value, ["domain"] = c.Domain, ["path"] = c.Path,
                        ["secure"] = c.IsSecure, ["httpOnly"] = c.IsHttpOnly, ["session"] = c.IsSession,
                        ["expirationDate"] = c.Expires.HasValue ? new DateTimeOffset(c.Expires.Value.ToUniversalTime()).ToUnixTimeSeconds() : (object)null
                    }).ToArray();
            });
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "读取 Cookie 失败：" + ex.Message); return Array.Empty<object>(); }
    }

    internal async Task<bool> SetExtensionCookieAsync(Dictionary<string, object> details)
    {
        return await OnCefUiAsync(async () =>
        {
            var manager = Browser?.CoreWebView2?.CookieManager;
            if (manager == null || details == null) return false;
            string GetS(string k) => details.TryGetValue(k, out var v) && v != null ? Convert.ToString(v) ?? "" : "";
            bool GetB(string k) => details.TryGetValue(k, out var v) && v is bool b && b;
            double? GetNum(string k) => details.TryGetValue(k, out var v) && v != null && double.TryParse(Convert.ToString(v), out double d) ? d : (double?)null;
            string url = GetS("url");
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https")) return false;
            DateTime? expires = null;
            double? exp = GetNum("expirationDate");
            if (exp.HasValue) expires = DateTimeOffset.FromUnixTimeSeconds((long)exp.Value).LocalDateTime;
            var cookie = new CoreWebView2Cookie
            {
                Url = url,
                Name = GetS("name"),
                Value = GetS("value"),
                Domain = GetS("domain"),
                Path = string.IsNullOrEmpty(GetS("path")) ? "/" : GetS("path"),
                IsSecure = GetB("secure"),
                IsHttpOnly = GetB("httpOnly"),
                SameSite = GetS("sameSite"),
                Expires = expires,
                IsSession = !expires.HasValue
            };
            bool ok = await manager.SetCookieAsync(cookie);
            if (ok) DispatcherQueue.TryEnqueue(() => BroadcastCookieChange(url, cookie.Name));
            return ok;
        });
    }

    internal async Task DeleteExtensionCookiesAsync(string url = null, string name = null)
    {
        await OnCefUiAsync(async () =>
        {
            var manager = Browser?.CoreWebView2?.CookieManager;
            if (manager == null) return false;
            string host = "";
            if (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri)) host = uri.Host;
            await manager.DeleteCookiesMatchingAsync(c =>
                (string.IsNullOrEmpty(host) || c.Domain == host || c.Domain == "." + host || host.EndsWith("." + c.Domain.TrimStart('.'), StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrEmpty(name) || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));
            DispatcherQueue.TryEnqueue(() => BroadcastCookieChange(url ?? "", name ?? ""));
            return true;
        });
    }

    private static void BroadcastCookieChange(string url, string name)
    {
        foreach (var ext in CefExtensionEngine.Extensions)
            if (ext.Enabled && CefExtensionRuntime.IsPermissionGranted(ext.Id, "cookies"))
                CefExtensionRuntime.Broadcast(ext.Id, new { t = "ext-cookies-changed", extId = ext.Id, url, name, removed = true });
    }

    private static string SuffixHash(string value)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value ?? ""));
        return "cg" + System.Convert.ToHexString(hash).Substring(0, 28).ToLowerInvariant();
    }
}
