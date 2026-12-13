using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage;
using Windows.System;

namespace Edge18.Desktop;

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
}
