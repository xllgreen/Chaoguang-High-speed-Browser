using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using Windows.Storage;
using Windows.System;

namespace Chaoguang.Desktop;

public sealed partial class DesktopDownloadPage : Page
{
    public DesktopDownloadPage()
    {
        InitializeComponent();
        Tasks.ItemsSource = DownloadManager.Items;
        EmptyHint.Visibility = DownloadManager.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private DesktopDownloadItem Item(object sender) => (sender as Button)?.Tag as DesktopDownloadItem;
    private void Pause_Click(object sender, RoutedEventArgs e) => DownloadManager.Pause(Item(sender));
    private void Resume_Click(object sender, RoutedEventArgs e) => DownloadManager.Resume(Item(sender));
    private void Cancel_Click(object sender, RoutedEventArgs e) => DownloadManager.Cancel(Item(sender));

    // 删除下载记录：进行中的任务会先被取消；必须二次确认。已落盘文件不会被删除。
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var item = Item(sender);
        if (item == null) return;
        bool active = item.Status == "进行中" || item.Status == "暂停中";
        var xamlRoot = MainWindow.Current?.Content?.XamlRoot ?? this.XamlRoot;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "删除下载记录",
            Content = active
                ? "该下载仍在进行中。删除记录会同时取消下载任务，并清理未完成的临时分块；已经下载完成的文件不受影响。确定继续吗？"
                : "确定从下载列表中删除这条记录吗？已经下载完成的文件不会被删除。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex)
        {
            await MainWindow.Current?.ShowMessageAsync("无法删除", ex.Message);
            return;
        }
        DownloadManager.DeleteRecord(item);
    }

    private async void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { var item = Item(sender); if (string.IsNullOrWhiteSpace(item?.ResultPath)) return; var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(item.ResultPath)); await Launcher.LaunchFolderAsync(folder); }
        catch (Exception ex) { await MainWindow.Current?.ShowMessageAsync("无法打开下载文件夹", ex.Message); }
    }

    private async void ClearCompleted_Click(object sender, RoutedEventArgs e)
    {
        int count = DownloadManager.Items.Count(i => i.ProgressVisible == Visibility.Collapsed);
        if (count == 0) return;
        var xamlRoot = MainWindow.Current?.Content?.XamlRoot ?? this.XamlRoot;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "清空已完成下载记录",
            Content = "确定从列表中移除 " + count + " 条已完成 / 已结束的下载记录吗？已下载的文件不会被删除。",
            PrimaryButtonText = "清空",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        }
        catch (Exception ex) { await MainWindow.Current?.ShowMessageAsync("无法清空记录", ex.Message); return; }
        DownloadManager.ClearCompletedRecords();
        EmptyHint.Visibility = DownloadManager.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
