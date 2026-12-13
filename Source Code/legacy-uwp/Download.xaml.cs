using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.AccessCache;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace App3
{
    public sealed partial class Download : Page
    {
        public Download()
        {
            InitializeComponent();
            Tasks.ItemsSource = ((App)Application.Current).DownloadList;
        }
        private Download_List Item(object sender) => (sender as Button)?.Tag as Download_List;
        public void CloseWebView() { }
        private void Pause_Click(object sender, RoutedEventArgs e) => DownloadManager.Pause(Item(sender));
        private void Resume_Click(object sender, RoutedEventArgs e) => DownloadManager.Resume(Item(sender));
        private void Cancel_Click(object sender, RoutedEventArgs e) => DownloadManager.Cancel(Item(sender));
        private async void Folder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var item = Item(sender);
                if (string.IsNullOrEmpty(item?.ResultPath)) return;
                var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(item.ResultPath));
                await Launcher.LaunchFolderAsync(folder);
            }
            catch (Exception ex) { await App.ShowErrorAsync("无法打开文件夹：" + ex.Message); }
        }
    }

    internal static class DownloadManager
    {
        private sealed class Transfer
        {
            public CoreWebView2DownloadOperation Operation;
            public CoreWebView2 Owner;
            public Download_List Item;
            public bool Paused, Cancelled;
            public long LastBytes;
            public readonly Stopwatch Clock = Stopwatch.StartNew();
            public TypedEventHandler<CoreWebView2DownloadOperation, object> ProgressHandler, StateHandler;
        }
        private static readonly Dictionary<Download_List, Transfer> transfers = new Dictionary<Download_List, Transfer>();
        private static readonly Dictionary<CoreWebView2, Action> deferredClosures = new Dictionary<CoreWebView2, Action>();
        private static readonly SemaphoreSlim pickerGate = new SemaphoreSlim(1, 1);

        public static bool DeferClose(CoreWebView2 owner, Action close)
        {
            foreach (var transfer in transfers.Values)
                if (transfer.Owner == owner) { deferredClosures[owner] = close; return true; }
            return false;
        }

        public static async void Starting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
        {
            var deferral = args.GetDeferral();
            args.Handled = true;
            bool locked = false;
            try
            {
                await pickerGate.WaitAsync();
                locked = true;
                var picker = new FileSavePicker { SuggestedFileName = Path.GetFileName(args.ResultFilePath), SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeChoices.Add("下载文件", new List<string> { "*" });
                var file = await picker.PickSaveFileAsync();
                if (file == null || string.IsNullOrEmpty(file.Path)) { args.Cancel = true; return; }
                args.ResultFilePath = file.Path;
                StorageApplicationPermissions.FutureAccessList.Add(file);
                var item = new Download_List { FileName = file.Name, Uri = args.DownloadOperation.Uri, ResultPath = file.Path, Status = "进行中", CanPause = true };
                var transfer = new Transfer { Owner = sender, Operation = args.DownloadOperation, Item = item };
                transfer.ProgressHandler = (s, e) => Update(transfer);
                transfer.StateHandler = (s, e) => Update(transfer);
                transfers.Add(item, transfer);
                transfer.Operation.BytesReceivedChanged += transfer.ProgressHandler;
                transfer.Operation.StateChanged += transfer.StateHandler;
                ((App)Application.Current).DownloadList.Insert(0, item);
                Update(transfer);
            }
            catch (Exception ex) { args.Cancel = true; await App.ShowErrorAsync("下载启动失败：" + ex.Message); }
            finally
            {
                if (locked) pickerGate.Release();
                deferral.Complete();
            }
        }

        private static async void Update(Transfer transfer)
        {
            try
            {
                var op = transfer.Operation;
                var item = transfer.Item;
                long bytes = Math.Max(0, op.BytesReceived);
                item.BytesReceived = (ulong)bytes;
                item.TotalBytes = (ulong)Math.Max(0, op.TotalBytesToReceive);
                if (transfer.Clock.ElapsedMilliseconds >= 400)
                {
                    item.SpeedBytesPerSecond = Math.Max(0, bytes - transfer.LastBytes) / transfer.Clock.Elapsed.TotalSeconds;
                    transfer.LastBytes = bytes;
                    transfer.Clock.Restart();
                }
                bool finished = op.State == CoreWebView2DownloadState.Completed || transfer.Cancelled;
                item.IsPaused = transfer.Paused;
                item.CanPause = op.State == CoreWebView2DownloadState.InProgress && !transfer.Paused;
                item.Status = op.State == CoreWebView2DownloadState.Completed ? "已完成" : transfer.Cancelled ? "已取消" : transfer.Paused ? "暂停中" :
                    op.State == CoreWebView2DownloadState.Interrupted ? "已中断：" + op.InterruptReason : "进行中";
                if (item.Status != "进行中") item.SpeedBytesPerSecond = 0;
                if (finished)
                {
                    op.BytesReceivedChanged -= transfer.ProgressHandler;
                    op.StateChanged -= transfer.StateHandler;
                    transfers.Remove(item);
                    Action close;
                    bool remaining = false;
                    foreach (var other in transfers.Values) if (other.Owner == transfer.Owner) remaining = true;
                    if (!remaining && deferredClosures.TryGetValue(transfer.Owner, out close))
                    {
                        deferredClosures.Remove(transfer.Owner);
                        close();
                    }
                }
                if (item.Status != "进行中" && item.Status != "暂停中") await ((App)Application.Current).SaveDownloadsAsync();
            }
            catch (Exception ex) { Debug.WriteLine("更新下载失败：" + ex); }
        }
        public static void Pause(Download_List item)
        {
            Transfer transfer;
            if (item == null || !transfers.TryGetValue(item, out transfer)) return;
            try { transfer.Paused = true; transfer.Operation.Pause(); Update(transfer); }
            catch (Exception ex) { transfer.Paused = false; _ = App.ShowErrorAsync(ex.Message); }
        }
        public static void Resume(Download_List item)
        {
            Transfer transfer;
            if (item == null) return;
            if (!transfers.TryGetValue(item, out transfer)) { item.Status = "需在原页重试"; return; }
            try
            {
                if (!transfer.Operation.CanResume) { item.Status = "当前任务不可恢复，请在原页重试"; return; }
                transfer.Paused = false;
                transfer.Clock.Restart();
                transfer.LastBytes = transfer.Operation.BytesReceived;
                transfer.Operation.Resume();
                Update(transfer);
            }
            catch (Exception ex) { _ = App.ShowErrorAsync(ex.Message); }
        }
        public static void Cancel(Download_List item)
        {
            Transfer transfer;
            if (item == null || !transfers.TryGetValue(item, out transfer)) return;
            try { transfer.Cancelled = true; transfer.Operation.Cancel(); Update(transfer); }
            catch (Exception ex) { _ = App.ShowErrorAsync(ex.Message); }
        }
    }
}
