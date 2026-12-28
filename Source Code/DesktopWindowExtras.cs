using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Chaoguang.Desktop.Cef;
using System.Text.Json;
using Windows.Storage;
using Windows.System;

namespace Chaoguang.Desktop;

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

// 隐私窗口外观标识 + 右侧滑出下载侧边栏 + 下载完成通知。
public sealed partial class MainWindow
{
    private Border downloadSidebar;
    private Border downloadSidebarDim;
    private TranslateTransform downloadSidebarTransform;
    private bool downloadSidebarOpen;
    private Border sharedSidebarDim;
    private TranslateTransform historyDrawerTransform;
    private TranslateTransform aiDrawerTransform;
    private SidebarKind activeSidebar = SidebarKind.None;
    private StackPanel toastLayer;

    private enum SidebarKind { None, Download, History, Ai }

    // 通用抽屉材质：仅用于已通过 UpdateCefHostBounds 收窄 CEF 宿主的侧边栏，不覆盖网页。
    private static Brush DrawerBackgroundBrush() =>
        ResolveThemeBrush("AcrylicBackgroundFillColorDefaultBrush",
            new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 32, 32, 38)));

    private static Brush DrawerBorderBrush() =>
        ResolveThemeBrush("ControlStrokeColorDefaultBrush",
            new SolidColorBrush(Microsoft.UI.Colors.LightGray));

    // Liquid Glass 风格的镜面高光：深色下克制、浅色下更明显，不使用透明窗口材质。
    private static Brush GlassSheenBrush(byte alpha = 150, bool vertical = false)
    {
        bool dark = Current?.RootGrid.ActualTheme == ElementTheme.Dark;
        byte a = dark ? (byte)Math.Max(28, alpha / 3) : alpha;
        var brush = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = vertical ? new Windows.Foundation.Point(0, 1) : new Windows.Foundation.Point(1, 0)
        };
        brush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 255, 255, 255), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(a, 255, 255, 255), Offset = 0.5 });
        brush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 255, 255, 255), Offset = 1 });
        return brush;
    }

    private static FrameworkElement WrapGlassContent(FrameworkElement content, bool drawer = false)
    {
        var shell = new Grid();
        shell.Children.Add(content);
        shell.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(drawer ? 12 : 16, 0, 16, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = GlassSheenBrush(),
            IsHitTestVisible = false
        });
        if (drawer)
            shell.Children.Add(new Border
            {
                Width = 1,
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = GlassSheenBrush(120, vertical: true),
                IsHitTestVisible = false
            });
        return shell;
    }

    // 抽屉滑出动画期间继续保持宿主收窄，等抽屉完全收起再一次性恢复页面宽度，避免网页横向跳动。
    private bool sidebarClosing;
    private double reservedSidebarWidth;

    private double ActiveSidebarWidth => sidebarClosing ? reservedSidebarWidth : activeSidebar switch
    {
        SidebarKind.Download => downloadSidebarOpen && downloadSidebar != null ? downloadSidebar.ActualWidth : 0,
        SidebarKind.History => historyLayer?.Visibility == Visibility.Visible && historyDrawer != null ? historyDrawer.ActualWidth : 0,
        SidebarKind.Ai => aiLayer?.Visibility == Visibility.Visible && aiDrawer != null ? aiDrawer.ActualWidth : 0,
        _ => 0
    };

    private void BeginSidebarClose()
    {
        reservedSidebarWidth = ActiveSidebarWidth;
        sidebarClosing = reservedSidebarWidth > 0;
    }

    private void EndSidebarClose()
    {
        sidebarClosing = false;
        reservedSidebarWidth = 0;
        UpdateCefHostBounds();
    }

    private void ResetSidebarCloseState()
    {
        sidebarClosing = false;
        reservedSidebarWidth = 0;
    }

    private void EnsureSharedSidebarDim()
    {
        if (sharedSidebarDim != null) return;
        sharedSidebarDim = new Border
        {
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 0, 0, 0)),
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(sharedSidebarDim, 3);
        sharedSidebarDim.Tapped += (_, _) => CloseAllSidebars();
        int insertAt = RootGrid.Children.IndexOf(PageArea);
        RootGrid.Children.Insert(Math.Max(0, insertAt + 1), sharedSidebarDim);
    }

    private void CloseAllSidebars()
    {
        if (downloadSidebarOpen) CloseDownloadSidebar();
        if (historyLayer?.Visibility == Visibility.Visible) CloseHistorySidebar();
        if (aiLayer?.Visibility == Visibility.Visible) CloseAiSidebar();
    }

    private void CloseOtherSidebars(SidebarKind keep)
    {
        if (keep != SidebarKind.Download && downloadSidebarOpen) CloseDownloadSidebar();
        if (keep != SidebarKind.History && historyLayer?.Visibility == Visibility.Visible) CloseHistorySidebar();
        if (keep != SidebarKind.Ai && aiLayer?.Visibility == Visibility.Visible) CloseAiSidebar();
    }

    // 统一弹窗外壳：保持窗口内 XAML ContentDialog，沿用现有快照垫底与 RunAfterDialogCloses 流程。
    private ContentDialog MakeDialog(string title, FrameworkElement content, double minWidth = 560, double maxContentHeight = 620,
        string primaryText = null, string secondaryText = null, string closeText = "关闭", bool scrollable = true)
    {
        FrameworkElement body = content;
        if (scrollable && content is not ScrollViewer)
        {
            body = new ScrollViewer
            {
                Content = content,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                MaxHeight = maxContentHeight
            };
        }
        var cardScale = new ScaleTransform { ScaleX = 0.96, ScaleY = 0.96 };
        var card = new Border
        {
            Child = body,
            Padding = new Thickness(6, 4, 6, 4),
            CornerRadius = new CornerRadius(8),
            Background = ResolveThemeBrush("ControlFillColorDefaultBrush",
                new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 32, 32, 38))),
            BorderBrush = ResolveThemeBrush("ControlStrokeColorDefaultBrush",
                new SolidColorBrush(Microsoft.UI.Colors.LightGray)),
            BorderThickness = new Thickness(1),
            RenderTransform = cardScale,
            Opacity = 0
        };
        card.Loaded += (_, _) =>
        {
            try
            {
                var sb = new Storyboard();
                var ease = new BackEase { Amplitude = 0.28, EasingMode = EasingMode.EaseOut };
                AddTimeline(sb, new DoubleAnimation { From = 0.96, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease }, cardScale, "ScaleX");
                AddTimeline(sb, new DoubleAnimation { From = 0.96, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(280)), EasingFunction = ease }, cardScale, "ScaleY");
                AddTimeline(sb, new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(200)), EnableDependentAnimation = true }, card, "Opacity");
                sb.Begin();
            }
            catch { card.Opacity = 1; cardScale.ScaleX = 1; cardScale.ScaleY = 1; }
        };
        return new ContentDialog
        {
            XamlRoot = PageArea?.XamlRoot,
            Title = title,
            Content = WrapGlassContent(card),
            MinWidth = minWidth,
            PrimaryButtonText = primaryText,
            SecondaryButtonText = secondaryText,
            CloseButtonText = closeText
        };
    }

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

    // 下载中心完整页（由侧边栏底部按钮进入）。
    private void OpenFullDownloadPage()
    {
        try
        {
            CloseDownloadSidebar();
            var back = new Button { Content = "← 返回浏览", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 8, 0, 0) };
            back.Click += (_, _) => ShowActiveTab();
            var wrapper = new StackPanel { Spacing = 4 };
            wrapper.Children.Add(back);
            wrapper.Children.Add(new DesktopDownloadPage());
            ShowCefView(null);
            PageArea.Children.Clear();
            PageArea.Children.Add(wrapper);
        }
        catch (Exception ex) { Status.Text = "打开下载页失败：" + ex.Message; }
    }

    private static Brush ResolveThemeBrush(string key, Brush fallback) =>
        Application.Current?.Resources?.TryGetValue(key, out var value) == true && value is Brush brush ? brush : fallback;

    // 导航选中态：浅色沿用原有淡蓝，深色提高对比度而不依赖透明材质。
    private static Brush SelectedNavBrush(bool active)
    {
        if (!active) return new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        bool dark = Current?.RootGrid.ActualTheme == ElementTheme.Dark;
        return new SolidColorBrush(dark
            ? Microsoft.UI.ColorHelper.FromArgb(255, 0x2C, 0x4C, 0x7C)
            : Microsoft.UI.ColorHelper.FromArgb(255, 0xD8, 0xEC, 0xFF));
    }

    private void AnimateSidebar(TranslateTransform transform, double from, double to, Action onComplete = null)
    {
        try
        {
            if (transform == null) { onComplete?.Invoke(); return; }
            // 滑入（to < from）用轻微回弹的弹性曲线，滑出保持平滑，模拟液态玻璃的柔和惯性。
            bool entering = to < from;
            var storyboard = new Storyboard();
            var animation = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(entering ? 280 : 210)),
                EasingFunction = entering
                    ? new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut }
                    : new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, "X");
            storyboard.Children.Add(animation);
            if (onComplete != null) storyboard.Completed += (_, _) => onComplete();
            storyboard.Begin();
        }
        catch { onComplete?.Invoke(); }
    }

    private void AnimateDownloadSidebar(double from, double to, Action onComplete = null) =>
        AnimateSidebar(downloadSidebarTransform, from, to, onComplete);

    // 下载中心：从窗口右侧滑出的侧边栏，点击遮罩或“关闭”收起，不阻挡浏览。
    private void ShowDownloadSidebar()
    {
        try
        {
            if (downloadSidebarOpen) { CloseDownloadSidebar(); return; }
            ResetSidebarCloseState();
            CloseOtherSidebars(SidebarKind.Download);
            if (downloadSidebarDim == null)
            {
                downloadSidebarDim = new Border
                {
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 0, 0, 0)),
                    Visibility = Visibility.Collapsed
                };
                Grid.SetRow(downloadSidebarDim, 3);
                downloadSidebarDim.Tapped += (_, _) => CloseDownloadSidebar();
                RootGrid.Children.Add(downloadSidebarDim);
            }
            if (downloadSidebar == null)
            {
                const double width = 420;
                downloadSidebarTransform = new TranslateTransform { X = width };
                var header = new Grid { Padding = new Thickness(14, 10, 8, 6) };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.Children.Add(new TextBlock
                {
                    Text = "下载中心",
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontSize = 16,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var close = new Button
                {
                    Width = 32,
                    Height = 32,
                    Padding = new Thickness(0),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Content = MenuIcon("\uE711"),
                    HorizontalAlignment = HorizontalAlignment.Right,
                };
                AutomationProperties.SetName(close, "关闭下载侧边栏");
                ToolTipService.SetToolTip(close, "关闭");
                close.Click += (_, _) => CloseDownloadSidebar();
                Grid.SetColumn(close, 1);
                header.Children.Add(close);

                var body = new StackPanel { Spacing = 8, Padding = new Thickness(12, 0, 12, 12) };
                body.Children.Add(header);
                body.Children.Add(new DesktopDownloadPage());
                var openFull = new Button { Content = "打开完整下载页 →", HorizontalAlignment = HorizontalAlignment.Right };
                openFull.Click += (_, _) => OpenFullDownloadPage();
                body.Children.Add(openFull);

                downloadSidebar = new Border
                {
                    Width = width,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Background = DrawerBackgroundBrush(),
                    BorderBrush = DrawerBorderBrush(),
                    BorderThickness = new Thickness(1, 0, 0, 0),
                    RenderTransform = downloadSidebarTransform,
                    Visibility = Visibility.Collapsed,
                    Child = WrapGlassContent(body, drawer: true)
                };
                Grid.SetRow(downloadSidebar, 3);
                RootGrid.Children.Add(downloadSidebar);
            }
            downloadSidebar.Visibility = Visibility.Visible;
            downloadSidebarDim.Visibility = Visibility.Visible;
            downloadSidebarOpen = true;
            activeSidebar = SidebarKind.Download;
            AnimateDownloadSidebar(420, 0);
            UpdateCefHostBounds();
        }
        catch (Exception ex) { Status.Text = "打开下载侧边栏失败：" + ex.Message; }
    }

    private void CloseDownloadSidebar()
    {
        if (!downloadSidebarOpen || downloadSidebar == null) return;
        BeginSidebarClose();
        downloadSidebarOpen = false;
        if (activeSidebar == SidebarKind.Download) activeSidebar = SidebarKind.None;
        UpdateCefHostBounds();
        AnimateDownloadSidebar(downloadSidebarTransform?.X ?? 0, 420, () =>
        {
            try
            {
                downloadSidebar.Visibility = Visibility.Collapsed;
                if (downloadSidebarDim != null) downloadSidebarDim.Visibility = Visibility.Collapsed;
            }
            catch { }
            EndSidebarClose();
        });
    }

    private void ShowDownloadBubble(FrameworkElement anchor) => ShowDownloadSidebar();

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
