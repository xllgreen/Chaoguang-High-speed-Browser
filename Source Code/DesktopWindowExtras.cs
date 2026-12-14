using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using System.Text.Json;
using Windows.Storage;
using Windows.System;

namespace Edge18.Desktop;

// ===================== 工作区 / 项目会话：按项目保存标签组 + 容器组合，一键切换 =====================
internal sealed class WorkspaceTab
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string ContainerId { get; set; } = "";
    public bool Pinned { get; set; }
}

internal sealed class Workspace
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public DateTime SavedUtc { get; set; } = DateTime.UtcNow;
    public List<WorkspaceTab> Tabs { get; set; } = new();
}

internal static class WorkspaceStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string FilePath => Path.Combine(Dir, "workspaces.json");

    public static List<Workspace> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<Workspace>>(File.ReadAllText(FilePath));
                if (list != null) return list;
            }
        }
        catch (Exception ex) { AppLog.Write("WORKSPACE", "读取失败：" + ex.Message); }
        return new List<Workspace>();
    }

    public static void Save(List<Workspace> list)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(list)); }
        catch (Exception ex) { AppLog.Write("WORKSPACE", "保存失败：" + ex.Message); }
    }
}

// 隐私窗口外观标识 + 非模态下载气泡 + 下载完成通知。
public sealed partial class MainWindow
{
    private Flyout downloadFlyout;
    private StackPanel toastLayer;

    // 隐私窗口：明显的紫色标题栏 + “隐私模式”徽标 + 顶部 chrome 淡紫染色 + 原生标题栏配色。
    private void ApplyPrivateModeChrome()
    {
        if (!privateMode) return;
        try
        {
            var purpleDeep = Windows.UI.Color.FromArgb(0xFF, 0x3A, 0x1E, 0x6E);
            var purple = Windows.UI.Color.FromArgb(0xFF, 0x5B, 0x2D, 0x9E);
            var white = new SolidColorBrush(Microsoft.UI.Colors.White);

            // 顶部 chrome（标题/标签/工具栏）一层淡紫染色，IsHitTestVisible=false 不影响交互与对比度。
            var tint = new Border
            {
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, 0x5B, 0x2D, 0x9E)),
                IsHitTestVisible = false
            };
            Grid.SetRow(tint, 0);
            Grid.SetRowSpan(tint, 3);
            RootGrid.Children.Add(tint);

            // 不透明深紫标题栏，并把原有图标/文字改白。
            AppTitleBar.Background = new SolidColorBrush(purpleDeep);
            if (AppTitleBar.Children.Count > 0 && AppTitleBar.Children[0] is StackPanel titleStack)
            {
                foreach (var ch in titleStack.Children)
                {
                    if (ch is FontIcon fi) fi.Foreground = white;
                    else if (ch is TextBlock tb) tb.Foreground = white;
                }
            }

            // 右侧“隐私模式”徽标（AppTitleBar 已为系统标题按钮预留 150px 右边距）。
            var badge = new Border
            {
                Background = new SolidColorBrush(purple),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 3, 10, 3),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE727", FontSize = 12, Foreground = white, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") },
                        new TextBlock { Text = "隐私模式", Foreground = white, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 }
                    }
                }
            };
            AppTitleBar.Children.Add(badge);

            // 原生标题栏 / 系统按钮配色（与自绘标题栏一致）。
            try
            {
                var tb = AppWindow.TitleBar;
                tb.BackgroundColor = purpleDeep;
                tb.InactiveBackgroundColor = purpleDeep;
                tb.ForegroundColor = Microsoft.UI.Colors.White;
                tb.ButtonBackgroundColor = purpleDeep;
                tb.ButtonInactiveBackgroundColor = purpleDeep;
                tb.ButtonForegroundColor = Microsoft.UI.Colors.White;
                tb.ButtonHoverBackgroundColor = purple;
                tb.ButtonPressedBackgroundColor = purple;
                tb.ButtonHoverForegroundColor = Microsoft.UI.Colors.White;
            }
            catch { }
        }
        catch { }
    }

    // 非模态下载气泡：锚定工具栏下载图标的轻量 Flyout，点击外部自动关闭，不阻挡浏览。
    private void OpenFullDownloadPage()
    {
        try
        {
            PageArea.Children.Clear();
            PageArea.Children.Add(new DesktopDownloadPage());
            var back = new Button { Content = "← 返回浏览", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 8, 0, 0) };
            back.Click += (_, _) => ShowActiveTab();
            // 把返回按钮放在下载页顶部：下载页自身是 Page，无法直接 Children.Add；改为把下载页包一层 StackPanel。
            var wrapper = new StackPanel { Spacing = 4 };
            wrapper.Children.Add(back);
            wrapper.Children.Add(new DesktopDownloadPage());
            PageArea.Children.Clear();
            PageArea.Children.Add(wrapper);
        }
        catch (Exception ex) { Status.Text = "打开下载页失败：" + ex.Message; }
    }

    private void ShowDownloadBubble(FrameworkElement anchor)
    {
        try
        {
            var page = new DesktopDownloadPage();
            var host = new StackPanel { Spacing = 6, Width = 440 };
            host.Children.Add(new TextBlock
            {
                Text = "下载中心",
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                FontSize = 15,
                Margin = new Thickness(6, 2, 0, 0)
            });
            host.Children.Add(page);
            var openFull = new Button { Content = "打开完整下载页 →", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            openFull.Click += (_, _) => { try { downloadFlyout?.Hide(); } catch { } OpenFullDownloadPage(); };
            host.Children.Add(openFull);
            if (downloadFlyout == null)
            {
                downloadFlyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
            }
            downloadFlyout.Content = host;
            var target = DownloadButton ?? anchor ?? (Tabs as FrameworkElement);
            if (target != null)
            {
                downloadFlyout.ShowAt(target, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
            }
        }
        catch (Exception ex)
        {
            Status.Text = "打开下载气泡失败：" + ex.Message;
        }
    }

    private void EnsureToastLayer()
    {
        if (toastLayer != null) return;
        toastLayer = new StackPanel
        {
            Spacing = 8,
            Width = 400,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 18, 0)
        };
        Grid.SetRow(toastLayer, 3);
        RootGrid.Children.Add(toastLayer);
    }

    // 下载完成 / 中断的应用内通知（InfoBar），8 秒自动消失，完成时可直接打开文件夹。
    private void OnDownloadFinished(DesktopDownloadItem item)
    {
        if (item == null) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                EnsureToastLayer();
                bool ok = item.Status == "已完成";
                var info = new InfoBar
                {
                    IsOpen = true,
                    IsClosable = true,
                    Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    Title = ok ? "下载完成" : "下载中断",
                    Message = item.FileName ?? "",
                    MaxWidth = 380,
                    Margin = new Thickness(0, 0, 0, 8)
                };
                if (ok && !string.IsNullOrWhiteSpace(item.ResultPath))
                {
                    var openFolder = new Button { Content = "打开文件夹" };
                    var path = item.ResultPath;
                    openFolder.Click += async (_, _) =>
                    {
                        try
                        {
                            var folder = await StorageFolder.GetFolderFromPathAsync(System.IO.Path.GetDirectoryName(path));
                            await Launcher.LaunchFolderAsync(folder);
                        }
                        catch { }
                    };
                    info.ActionButton = openFolder;
                }
                toastLayer.Children.Add(info);

                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
                timer.Tick += (s, _) =>
                {
                    timer.Stop();
                    try { if (toastLayer.Children.Contains(info)) toastLayer.Children.Remove(info); } catch { }
                };
                timer.Start();
            }
            catch { }
        });
    }

    // ===================== 工作区 / 项目会话 =====================

    private List<WorkspaceTab> CollectWorkspaceTabs()
    {
        var result = new List<WorkspaceTab>();
        foreach (var t in browserTabs.ToList())
        {
            string url = t.View?.CoreWebView2?.Source ?? t.Url;
            if (string.IsNullOrWhiteSpace(url) || url == "about:blank") continue;
            result.Add(new WorkspaceTab
            {
                Url = url,
                Title = string.IsNullOrWhiteSpace(t.Title) ? url : t.Title,
                ContainerId = t.ContainerId ?? "",
                Pinned = t.Pinned
            });
        }
        return result;
    }

    private async Task SaveCurrentAsWorkspaceAsync()
    {
        var tabs = CollectWorkspaceTabs();
        if (tabs.Count == 0) { await ShowMessageAsync("保存工作区", "当前没有可保存的标签页。"); return; }

        var nameBox = new TextBox { PlaceholderText = "例如：项目A、调研、客户X" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "把当前窗口的标签顺序、固定状态与所属容器保存为项目工作区，之后可在命令面板（Ctrl+K）或工作区管理中一键切换。多窗口 / 分屏布局不在此版本保存。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75
        });
        panel.Children.Add(nameBox);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "保存当前会话为工作区",
            Content = panel,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        string name = (nameBox.Text ?? "").Trim();
        if (name.Length == 0) name = "工作区 " + (WorkspaceStore.Load().Count + 1);
        var all = WorkspaceStore.Load();
        all.Add(new Workspace { Name = name, Tabs = tabs, SavedUtc = DateTime.UtcNow });
        WorkspaceStore.Save(all);
        Status.Text = "已保存工作区 “" + name + "”（" + tabs.Count + " 个标签）。";
    }

    private async Task ShowWorkspacesAsync()
    {
        var panel = new StackPanel { Spacing = 8 };
        ContentDialog dlg = null;

        void Rebuild()
        {
            panel.Children.Clear();
            var all = WorkspaceStore.Load();

            var saveNew = new Button { Content = "把当前会话另存为新工作区" };
            saveNew.Click += (_, _) => _ = SaveCurrentAsWorkspaceAsync();
            panel.Children.Add(saveNew);

            if (all.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = "还没有工作区。打开一组项目标签（可含不同容器）后，点上方按钮保存。", Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
                return;
            }

            foreach (var ws in all.OrderByDescending(w => w.SavedUtc).ToList())
            {
                var cap = ws;
                var title = new TextBlock { Text = cap.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                var meta = new TextBlock { Text = cap.Tabs.Count + " 个标签 · " + cap.SavedUtc.ToLocalTime().ToString("MM-dd HH:mm"), Opacity = 0.65, FontSize = 12 };

                var sw = new Button { Content = "切换" };
                sw.Click += async (_, _) =>
                {
                    try { dlg?.Hide(); } catch { }
                    await SwitchWorkspaceAsync(cap);
                };
                var upd = new Button { Content = "用当前会话更新" };
                upd.Click += (_, _) =>
                {
                    var cur = CollectWorkspaceTabs();
                    var list = WorkspaceStore.Load();
                    var f = list.FirstOrDefault(x => x.Id == cap.Id);
                    if (f != null)
                    {
                        f.Tabs = cur;
                        f.SavedUtc = DateTime.UtcNow;
                        WorkspaceStore.Save(list);
                        Status.Text = "已更新工作区 “" + f.Name + "”。";
                    }
                    Rebuild();
                };
                var del = new Button { Content = "删除" };
                del.Click += (_, _) =>
                {
                    var list = WorkspaceStore.Load();
                    list.RemoveAll(x => x.Id == cap.Id);
                    WorkspaceStore.Save(list);
                    Rebuild();
                };

                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                btnRow.Children.Add(sw);
                btnRow.Children.Add(upd);
                btnRow.Children.Add(del);

                var card = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 0, 12) };
                card.Children.Add(title);
                card.Children.Add(meta);
                card.Children.Add(btnRow);
                panel.Children.Add(card);
            }
        }

        Rebuild();

        dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "工作区 / 项目会话",
            Content = new ScrollViewer { Content = panel, MaxHeight = 480, Width = 470 },
            CloseButtonText = "关闭"
        };
        await dlg.ShowAsync();
    }

    private async Task SwitchWorkspaceAsync(Workspace ws)
    {
        if (ws == null) return;
        try
        {
            var containers = ContainerStore.Load();

            // 阶段一：当前标签仍在时预解析所有容器环境（含异步等待），避免清空后出现无标签空窗期。
            var plan = new List<(WorkspaceTab Wt, string Cid, CoreWebView2Environment Env)>();
            foreach (var wt in ws.Tabs)
            {
                if (wt == null || string.IsNullOrWhiteSpace(wt.Url)) continue;
                string cid = wt.ContainerId ?? "";
                CoreWebView2Environment env = null;
                if (!string.IsNullOrEmpty(cid))
                {
                    var c = containers.FirstOrDefault(x => x.Id == cid);
                    if (c != null)
                    {
                        try { env = await GetContainerEnvAsync(c); }
                        catch (Exception ex)
                        {
                            AppLog.Write("WORKSPACE", "容器环境恢复失败，退化为普通标签：" + ex.Message);
                            env = null;
                            cid = "";
                        }
                    }
                    else
                    {
                        cid = ""; // 容器已被删除，退化为普通标签
                    }
                }
                plan.Add((wt, cid, env));
            }

            // 阶段二：同步关闭当前全部标签（工作区已保存，可随时切回）。
            foreach (var t in browserTabs.ToList())
            {
                try { t.View?.Close(); } catch { }
                try { Tabs.TabItems.Remove(t.Item); } catch { }
                browserTabs.Remove(t);
            }

            // 阶段三：按保存顺序同步重建（env 已就绪，循环内不再 await）。
            int opened = 0;
            foreach (var (wt, cid, env) in plan)
            {
                var tab = CreateTab(wt.Url, false, string.IsNullOrEmpty(cid) ? null : cid, env);
                tab.Title = string.IsNullOrWhiteSpace(wt.Title) ? wt.Url : wt.Title;
                try { tab.Item.Header = tab.Title; } catch { }
                tab.Pinned = wt.Pinned;
                try { tab.Item.IsClosable = !wt.Pinned; } catch { }
                opened++;
            }

            if (Tabs.TabItems.Count == 0) CreateTab(NewTabUrl);
            if (Tabs.TabItems.Count > 0) Tabs.SelectedIndex = 0;
            SaveSession();
            Status.Text = "已切换到工作区 “" + ws.Name + "”（" + opened + " 个标签）。";
        }
        catch (Exception ex)
        {
            AppLog.Write("WORKSPACE", "切换工作区失败：" + ex);
            await ShowMessageAsync("切换工作区失败", ex.Message);
        }
    }
}
