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

    public static BrowserContainer Add(string name, string colorHex)
    {
        var all = Load();
        string id = Guid.NewGuid().ToString("N");
        var c = new BrowserContainer
        {
            Id = id,
            Name = name,
            ColorHex = colorHex,
            ProfileDir = Path.Combine(RootDir, "containers", id)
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
}

public sealed partial class MainWindow
{
    private readonly Dictionary<string, CoreWebView2Environment> containerEnvs = new();

    private async Task<CoreWebView2Environment> GetContainerEnvAsync(BrowserContainer c)
    {
        if (containerEnvs.TryGetValue(c.Id, out var cached)) return cached;
        try { Directory.CreateDirectory(c.ProfileDir); } catch { }
        var options = new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = false };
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
            ToolTipService.SetToolTip(tab.Item, "容器：" + c.Name + "（独立登录环境）");
        }
        catch { }
    }

    private async Task OpenContainerTabAsync(BrowserContainer c)
    {
        try
        {
            var env = await GetContainerEnvAsync(c);
            CreateTab(NewTabUrl, true, c.Id, env);
            Status.Text = "已在容器 “" + c.Name + "” 中新开标签（独立 Cookie / 登录态）。";
        }
        catch (Exception ex)
        {
            AppLog.Write("CONTAINER", "打开容器失败：" + ex.Message);
            await ShowMessageAsync("容器标签失败", ex.Message);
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
                var it = new MenuFlyoutItem { Text = "打开容器：" + c.Name };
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

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "容器使用独立的浏览器用户目录（独立 Cookie、缓存与登录态），可在同一窗口多开账号互不串号。容器内不加载扩展。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(nameBox);
        panel.Children.Add(colorBox);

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
        var c = ContainerStore.Add(name, hex);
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
                var name = new TextBlock { Text = c.Name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var open = new Button { Content = "打开" };
                open.Click += (_, _) => _ = OpenContainerTabAsync(cap);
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
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                row.Children.Add(dot);
                row.Children.Add(name);
                row.Children.Add(open);
                row.Children.Add(del);
                panel.Children.Add(row);
            }
        }
        Rebuild();

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "管理容器",
            Content = new ScrollViewer { Content = panel, MaxHeight = 440, Width = 420 },
            CloseButtonText = "关闭"
        };
        await dlg.ShowAsync();
    }
}
