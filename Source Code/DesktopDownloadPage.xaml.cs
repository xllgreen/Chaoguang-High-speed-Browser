using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Diagnostics;
using Windows.Storage;
using Windows.System;

namespace Edge18.Desktop;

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
    private async void Folder_Click(object sender, RoutedEventArgs e)
    {
        try { var item = Item(sender); if (string.IsNullOrWhiteSpace(item?.ResultPath)) return; var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(item.ResultPath)); await Launcher.LaunchFolderAsync(folder); }
        catch (Exception ex) { await MainWindow.Current?.ShowMessageAsync("无法打开下载文件夹", ex.Message); }
    }
}
