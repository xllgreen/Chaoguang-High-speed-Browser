using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;

namespace Edge18.Desktop;

// ===================== 容器（多账号隔离）存储 =====================
internal sealed class BrowserContainer
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ColorHex { get; set; } = "#FF5B2D9E";
    public string ProfileDir { get; set; } = "";
    // 每容器独立代理（Chromium --proxy-server 参数），留空表示直连。
    public string Proxy { get; set; } = "";
    // 临时容器：浏览器退出 / 下次启动时自动清除其 profile 目录与登录态。
    public bool IsTemporary { get; set; }
}

internal static class ContainerStore
{
    private static string RootDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string FilePath => Path.Combine(RootDir, "containers.json");

    public static List<BrowserContainer> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<BrowserContainer>>(File.ReadAllText(FilePath));
                if (list != null) return list;
            }
        }
        catch { }
        return new List<BrowserContainer>();
    }

    public static void Save(List<BrowserContainer> list)
    {
        try { Directory.CreateDirectory(RootDir); File.WriteAllText(FilePath, JsonSerializer.Serialize(list)); }
        catch (Exception ex) { AppLog.Write("CONTAINER", "保存失败：" + ex.Message); }
    }

    public static BrowserContainer Add(string name, string colorHex, string proxy = "", bool isTemporary = false)
    {
        var all = Load();
        string id = Guid.NewGuid().ToString("N");
        var c = new BrowserContainer
        {
            Id = id,
            Name = name,
            ColorHex = colorHex,
            ProfileDir = Path.Combine(RootDir, "containers", id),
            Proxy = proxy ?? "",
            IsTemporary = isTemporary
        };
        all.Add(c);
        Save(all);
        return c;
    }

    public static void Remove(string id)
    {
        var all = Load();
        all.RemoveAll(x => x.Id == id);
        Save(all);
    }

    // 启动时清理上次标记为“临时”的容器：删除其 profile 目录并从列表移除。
    // 若目录仍被残留进程占用则保留条目，下次启动再试，避免遗留孤儿目录。
    public static void PurgeTemporaryOnStartup()
    {
        try
        {
            var all = Load();
            var temp = all.Where(x => x.IsTemporary).ToList();
            if (temp.Count == 0) return;
            bool changed = false;
            foreach (var c in temp)
            {
                bool deleted = true;
                try
                {
                    if (Directory.Exists(c.ProfileDir))
                    {
                        Directory.Delete(c.ProfileDir, true);
                        deleted = !Directory.Exists(c.ProfileDir);
                    }
                }
                catch (Exception ex)
                {
                    deleted = false;
                    AppLog.Write("CONTAINER", "临时容器目录清除失败（可能仍被占用），将在下次启动重试：" + ex.Message);
                }
                if (deleted)
                {
                    all.Remove(c);
                    changed = true;
                }
            }
            if (changed) Save(all);
        }
        catch (Exception ex) { AppLog.Write("CONTAINER", "临时容器清理失败：" + ex.Message); }
    }

    public static Windows.UI.Color ParseColor(string hex)
    {
        try
        {
            hex = (hex ?? "").TrimStart('#');
            if (hex.Length == 6) hex = "FF" + hex;
            if (hex.Length == 8)
            {
                byte a = Convert.ToByte(hex.Substring(0, 2), 16);
                byte r = Convert.ToByte(hex.Substring(2, 2), 16);
                byte g = Convert.ToByte(hex.Substring(4, 2), 16);
                byte b = Convert.ToByte(hex.Substring(6, 2), 16);
                return Windows.UI.Color.FromArgb(a, r, g, b);
            }
        }
        catch { }
        return Windows.UI.Color.FromArgb(255, 91, 45, 158);
    }

    // 校验并规范化用户输入的颜色：接受 #RGB / #RRGGBB / #AARRGGBB（# 可省略），统一输出大写 #AARRGGBB。
    public static bool TryNormalizeHex(string input, out string normalized)
    {
        normalized = null;
        try
        {
            string h = (input ?? "").Trim().TrimStart('#');
            if (h.Length == 3)
                h = string.Concat(h.Select(ch => new string(ch, 2))); // #RGB → #RRGGBB
            if (h.Length == 6) h = "FF" + h;
            if (h.Length != 8) return false;
            foreach (char ch in h) if (!Uri.IsHexDigit(ch)) return false;
            _ = Convert.ToByte(h.Substring(0, 2), 16);
            _ = Convert.ToByte(h.Substring(2, 2), 16);
            _ = Convert.ToByte(h.Substring(4, 2), 16);
            _ = Convert.ToByte(h.Substring(6, 2), 16);
            normalized = "#" + h.ToUpperInvariant();
            return true;
        }
        catch { return false; }
    }
}

public sealed partial class MainWindow
{
    private readonly Dictionary<string, CoreWebView2Environment> containerEnvs = new();

    private async Task<CoreWebView2Environment> GetContainerEnvAsync(BrowserContainer c)
    {
        if (containerEnvs.TryGetValue(c.Id, out var cached)) return cached;
        try { Directory.CreateDirectory(c.ProfileDir); } catch { }
        var options = new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = false };
        // 每容器独立代理：通过 Chromium 的 --proxy-server 启动参数注入到该容器自己的浏览器进程。
        var proxy = (c.Proxy ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(proxy))
        {
            options.AdditionalBrowserArguments = "--proxy-server=" + proxy;
        }
        var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, c.ProfileDir, options);
        containerEnvs[c.Id] = env;
        return env;
    }

    private void Containers_AttachTab(BrowserTab tab, CoreWebView2 core)
    {
        if (tab == null || string.IsNullOrEmpty(tab.ContainerId)) return;
        var c = ContainerStore.Load().FirstOrDefault(x => x.Id == tab.ContainerId);
        if (c == null) return;
        try
        {
            tab.Item.IconSource = new FontIconSource
            {
                Glyph = "\u25CF",
                FontSize = 10,
                Foreground = new SolidColorBrush(ContainerStore.ParseColor(c.ColorHex))
            };
            string tip = "容器：" + c.Name + "（独立登录环境）";
            if (!string.IsNullOrWhiteSpace(c.Proxy)) tip += " · 代理 " + c.Proxy;
            if (c.IsTemporary) tip += " · 临时";
            ToolTipService.SetToolTip(tab.Item, tip);
        }
        catch { }
    }

    private async Task OpenContainerTabAsync(BrowserContainer c)
    {
        try
        {
            var env = await GetContainerEnvAsync(c);
            CreateTab(NewTabUrl, true, c.Id, env);
            Status.Text = "已在容器 “" + c.Name + "” 中新开标签（独立 Cookie / 登录态" + (string.IsNullOrWhiteSpace(c.Proxy) ? "" : " / 代理 " + c.Proxy) + "）。";
        }
        catch (Exception ex)
        {
            AppLog.Write("CONTAINER", "打开容器失败：" + ex.Message);
            await ShowMessageAsync("容器标签失败", ex.Message);
        }
    }

    // 一键清空容器数据：有打开的标签时就地清除该 profile 的全部浏览数据；
    // 完全没有标签时丢弃缓存环境并尽力删除 profile 目录；存在已休眠标签时提示先恢复/关闭。
    private async Task ClearContainerDataAsync(BrowserContainer c)
    {
        if (c == null) return;
        try
        {
            var activeTab = browserTabs.FirstOrDefault(t => t.ContainerId == c.Id && t.View?.CoreWebView2 != null);
            if (activeTab != null)
            {
                await activeTab.View.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile);
                Status.Text = "已清空容器 “" + c.Name + "” 的 Cookie、缓存与站点数据（打开的标签已就地清除）。";
                return;
            }

            bool hasHibernated = browserTabs.Any(t => t.ContainerId == c.Id);
            if (hasHibernated)
            {
                await ShowMessageAsync("清空容器数据", "该容器有已休眠的标签。请先恢复或关闭这些标签后再清空；或直接“删除”容器以移除整个容器与其数据。");
                return;
            }

            containerEnvs.Remove(c.Id);
            try
            {
                if (Directory.Exists(c.ProfileDir)) Directory.Delete(c.ProfileDir, true);
                Status.Text = "已清空容器 “" + c.Name + "” 的本地数据。";
            }
            catch (Exception ex)
            {
                AppLog.Write("CONTAINER", "清空目录失败：" + ex.Message);
                await ShowMessageAsync("清空容器数据", "容器配置目录被占用，无法直接删除。请关闭该容器的所有标签或退出浏览器后重试，或直接“删除”容器。\n" + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("CONTAINER", "清空容器数据失败：" + ex.Message);
            await ShowMessageAsync("清空容器数据失败", ex.Message);
        }
    }

    private MenuFlyoutSubItem BuildContainerMenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "容器标签（多账号隔离）", Icon = MenuIcon("\uE7C8") };
        var neu = new MenuFlyoutItem { Text = "新建容器标签…" };
        neu.Click += (_, _) => _ = NewContainerAsync();
        var mgr = new MenuFlyoutItem { Text = "管理容器…" };
        mgr.Click += (_, _) => _ = ManageContainersAsync();
        sub.Items.Add(neu);
        sub.Items.Add(mgr);

        var all = ContainerStore.Load();
        if (all.Count > 0)
        {
            sub.Items.Add(new MenuFlyoutSeparator());
            foreach (var c in all)
            {
                var cap = c;
                var it = new MenuFlyoutItem { Text = "打开容器：" + c.Name + (c.IsTemporary ? "（临时）" : "") };
                it.Click += (_, _) => _ = OpenContainerTabAsync(cap);
                sub.Items.Add(it);
            }
        }
        return sub;
    }

    private static readonly (string Name, string Hex)[] ContainerColors =
    {
        ("紫色", "#FF5B2D9E"), ("蓝色", "#FF1F6FEB"), ("绿色", "#FF1A7F37"),
        ("橙色", "#FFD4760A"), ("红色", "#FFCF222E"), ("青色", "#FF0E7490")
    };

    private async Task NewContainerAsync()
    {
        var nameBox = new TextBox { PlaceholderText = "例如：工作、小号、客户A" };
        var colorBox = new ComboBox();
        foreach (var (n, _) in ContainerColors) colorBox.Items.Add(n);
        colorBox.SelectedIndex = 0;
        var customColorBox = new TextBox { PlaceholderText = "自定义颜色（可选），如 #1F6FEB 或 #CC1F6FEB；填写后覆盖左侧预设" };
        var proxyBox = new TextBox { PlaceholderText = "代理（可选），如 127.0.0.1:7890 或 socks5://127.0.0.1:1080；留空直连" };
        var tempCheck = new CheckBox { Content = "临时容器：退出浏览器后自动清除其 Cookie / 登录态与本地数据" };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "容器使用独立的浏览器用户目录（独立 Cookie、缓存与登录态），可在同一窗口多开账号互不串号。容器内不加载扩展；可单独配置代理或设为退出即清的临时容器。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(nameBox);
        panel.Children.Add(colorBox);
        panel.Children.Add(customColorBox);
        panel.Children.Add(proxyBox);
        panel.Children.Add(tempCheck);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "新建容器",
            Content = panel,
            PrimaryButtonText = "创建并打开",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        string name = (nameBox.Text ?? "").Trim();
        if (name.Length == 0) name = "容器" + (ContainerStore.Load().Count + 1);
        int ci = Math.Max(0, colorBox.SelectedIndex);
        string hex = ContainerColors[ci].Hex;
        string customHex = (customColorBox.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(customHex))
        {
            if (ContainerStore.TryNormalizeHex(customHex, out string normalized))
                hex = normalized;
            else
                Status.Text = "自定义颜色格式无效（应为 #RGB / #RRGGBB / #AARRGGBB），已改用预设颜色。";
        }
        string proxy = (proxyBox.Text ?? "").Trim();
        bool temporary = tempCheck.IsChecked == true;
        var c = ContainerStore.Add(name, hex, proxy, temporary);
        await OpenContainerTabAsync(c);
    }

    private async Task ManageContainersAsync()
    {
        var panel = new StackPanel { Spacing = 8 };
        void Rebuild()
        {
            panel.Children.Clear();
            var all = ContainerStore.Load();
            if (all.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = "还没有容器。新建一个即可在独立登录环境中打开标签。", Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
                return;
            }
            foreach (var c in all)
            {
                var cap = c;
                var dot = new FontIcon
                {
                    Glyph = "\u25CF",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(ContainerStore.ParseColor(c.ColorHex))
                };
                string suffix = (cap.IsTemporary ? " · 临时" : "") + (string.IsNullOrWhiteSpace(cap.Proxy) ? "" : " · 代理 " + cap.Proxy);
                var name = new TextBlock
                {
                    Text = cap.Name + suffix,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                };
                var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                topRow.Children.Add(dot);
                topRow.Children.Add(name);

                var open = new Button { Content = "打开" };
                open.Click += (_, _) => _ = OpenContainerTabAsync(cap);
                var clear = new Button { Content = "清空数据" };
                clear.Click += (_, _) => _ = ClearContainerDataAsync(cap);
                var del = new Button { Content = "删除" };
                del.Click += (_, _) =>
                {
                    ContainerStore.Remove(cap.Id);
                    if (!containerEnvs.ContainsKey(cap.Id))
                    {
                        try { if (Directory.Exists(cap.ProfileDir)) Directory.Delete(cap.ProfileDir, true); }
                        catch (Exception ex) { AppLog.Write("CONTAINER", "删除目录失败（可能正在使用）：" + ex.Message); }
                    }
                    Rebuild();
                };
                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                btnRow.Children.Add(open);
                btnRow.Children.Add(clear);
                btnRow.Children.Add(del);

                var card = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 12) };
                card.Children.Add(topRow);
                card.Children.Add(btnRow);
                panel.Children.Add(card);
            }
        }
        Rebuild();

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "管理容器",
            Content = new ScrollViewer { Content = panel, MaxHeight = 460, Width = 440 },
            CloseButtonText = "关闭"
        };
        await dlg.ShowAsync();
    }

    // 标签右键“移动到容器”子菜单：每次菜单打开时按最新容器列表重建，并标记当前所在容器。
    private void PopulateMoveToContainerSubmenu(MenuFlyoutSubItem sub, BrowserTab tab)
    {
        if (sub == null || tab == null) return;
        sub.Items.Clear();

        if (privateMode)
        {
            sub.Items.Add(new MenuFlyoutItem { Text = "隐私窗口不使用容器", IsEnabled = false });
            return;
        }

        var all = ContainerStore.Load();
        string currentId = tab.ContainerId ?? "";

        if (all.Count == 0)
        {
            var none = new MenuFlyoutItem { Text = "暂无容器，点此新建…" };
            none.Click += (_, _) => _ = NewContainerAsync();
            sub.Items.Add(none);
            return;
        }

        foreach (var c in all)
        {
            var cap = c;
            bool isCurrent = string.Equals(cap.Id, currentId, StringComparison.OrdinalIgnoreCase);
            var it = new MenuFlyoutItem
            {
                Text = (isCurrent ? "✓ 当前容器：" : "移动到：") + cap.Name + (cap.IsTemporary ? "（临时）" : ""),
                IsEnabled = !isCurrent
            };
            if (!isCurrent) it.Click += (_, _) => _ = MoveTabToContainerAsync(tab, cap);
            sub.Items.Add(it);
        }

        if (!string.IsNullOrEmpty(currentId))
        {
            sub.Items.Add(new MenuFlyoutSeparator());
            var outItem = new MenuFlyoutItem { Text = "移出容器（回到默认环境）" };
            outItem.Click += (_, _) => _ = MoveTabToContainerAsync(tab, null);
            sub.Items.Add(outItem);
        }

        sub.Items.Add(new MenuFlyoutSeparator());
        var neu = new MenuFlyoutItem { Text = "新建容器…" };
        neu.Click += (_, _) => _ = NewContainerAsync();
        sub.Items.Add(neu);
    }

    // WebView2 的容器环境（独立 Cookie / 登录态）在创建时绑定，无法就地更改，
    // 因此“移动”= 在目标环境用同一 URL 新开标签并关闭旧标签。target 为 null 表示移回默认环境。
    private async Task MoveTabToContainerAsync(BrowserTab tab, BrowserContainer target)
    {
        if (tab == null) return;
        string targetId = target?.Id;
        string currentId = tab.ContainerId ?? "";
        if (string.Equals(currentId, targetId ?? "", StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = target == null ? "该标签已在默认环境。" : "该标签已在容器 “" + target.Name + "” 中。";
            return;
        }

        string url = tab.View?.CoreWebView2?.Source ?? tab.Url;
        if (string.IsNullOrWhiteSpace(url) || url == "about:blank") url = tab.Url;

        CoreWebView2Environment env;
        if (target != null)
        {
            try { env = await GetContainerEnvAsync(target); }
            catch (Exception ex)
            {
                await ShowMessageAsync("移动到容器失败", ex.Message);
                return;
            }
        }
        else
        {
            env = environment;
            if (env == null) { Status.Text = "默认浏览器环境尚未就绪，请稍后再试。"; return; }
        }

        bool wasPinned = tab.Pinned;
        BrowserTab created;
        try
        {
            created = CreateTab(url, true, targetId, env);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("移动到容器失败", ex.Message);
            return;
        }

        if (wasPinned && created != null)
        {
            created.Pinned = true;
            created.Item.IsClosable = false;
        }

        Status.Text = target != null
            ? "已在容器 “" + target.Name + "” 中打开该页面，并关闭原标签。"
            : "已将该标签移出容器，回到默认环境。";

        // RemoveTab 不检查固定状态；若旧标签有活动下载，下载管理器会延迟到下载结束后再真正关闭。
        RemoveTab(tab);
        SaveSession();
    }
}
