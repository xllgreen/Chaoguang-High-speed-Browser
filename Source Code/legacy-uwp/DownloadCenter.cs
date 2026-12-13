using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace App3
{
    // All entry points must be called on the application's XAML UI thread.
    public static class DownloadCenter
    {
        private sealed class Transfer
        {
            internal Download_List Item;
            internal CoreWebView2DownloadOperation Operation;
            internal WeakReference<CoreWebView2> Source;
            internal TypedEventHandler<CoreWebView2DownloadOperation, object> BytesHandler;
            internal TypedEventHandler<CoreWebView2DownloadOperation, object> StateHandler;
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal double SampleTime;
            internal ulong SampleBytes;
            internal double LastBytesTime;
            internal bool Cancelled;
            internal bool Busy;
            internal bool Detached;
            internal string SavedTerminal;
        }

        private sealed class Row
        {
            internal Download_List Item;
            internal TextBlock Details;
            internal ProgressBar Progress;
            internal Button Pause;
            internal Button Resume;
            internal Button Cancel;
            internal Button Retry;
            internal Button ConfirmRetry;
            internal Button DismissRetry;
            internal StackPanel Confirmation;
        }

        private static readonly SemaphoreSlim PickerGate = new SemaphoreSlim(1, 1);
        private static readonly Dictionary<Download_List, Transfer> Transfers = new Dictionary<Download_List, Transfer>();
        private static Task showing;
        private static ContentDialog currentDialog;
        private static TaskCompletionSource<bool> dialogClosed;
        private static App CurrentApp => (App)Application.Current;

        public static async void OnDownloadStarting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
        {
            Deferral deferral = null;
            Transfer transfer = null;
            Exception failure = null;
            bool pickerHeld = false;
            try
            {
                deferral = args.GetDeferral();
                args.Handled = true;
                args.Cancel = true;
                await PickerGate.WaitAsync();
                pickerHeld = true;
                var operation = args.DownloadOperation;
                string name = Path.GetFileName(args.ResultFilePath);
                if (string.IsNullOrWhiteSpace(name)) name = "下载文件";
                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.Downloads,
                    SuggestedFileName = name
                };
                // FileSavePicker requires a concrete extension (unlike FileOpenPicker).
                string extension = Path.GetExtension(name);
                if (string.IsNullOrWhiteSpace(extension) || extension.Length > 32 ||
                    extension.Skip(1).Any(c => !char.IsLetterOrDigit(c))) extension = ".download";
                picker.FileTypeChoices.Add("下载文件", new List<string> { extension });
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;
                args.ResultFilePath = file.Path;
                var item = new Download_List
                {
                    FileName = file.Name,
                    Uri = operation.Uri,
                    ResultPath = file.Path,
                    Status = "进行中"
                };
                transfer = new Transfer
                {
                    Item = item,
                    Operation = operation,
                    Source = new WeakReference<CoreWebView2>(sender)
                };
                transfer.BytesHandler = (download, unused) => OnBytesChanged(transfer);
                transfer.StateHandler = (download, unused) => OnStateChanged(transfer);
                Transfers.Add(item, transfer);
                operation.BytesReceivedChanged += transfer.BytesHandler;
                operation.StateChanged += transfer.StateHandler;
                CurrentApp.DownloadList.Insert(0, item);
                Update(transfer, true);
                args.Cancel = false;
            }
            catch (Exception ex)
            {
                failure = ex;
                try { args.Cancel = true; }
                catch (Exception cancelError) { failure = new AggregateException(ex, cancelError); }
            }
            finally
            {
                if (pickerHeld) PickerGate.Release();
                if (deferral != null)
                {
                    try { deferral.Complete(); }
                    catch (Exception ex) { failure = failure == null ? ex : new AggregateException(failure, ex); }
                }
            }
            if (failure != null)
            {
                if (transfer != null) await UnavailableAsync(transfer, failure);
                else await ReportAsync("启动下载失败：" + failure.Message);
            }
        }

        private static ulong NonNegative(long value) => value > 0 ? (ulong)value : 0;

        private static void Update(Transfer transfer, bool sample)
        {
            var operation = transfer.Operation;
            if (operation == null) return;
            var item = transfer.Item;
            item.BytesReceived = NonNegative(operation.BytesReceived);
            item.TotalBytes = NonNegative(operation.TotalBytesToReceive);
            double now = transfer.Clock.Elapsed.TotalSeconds;
            double elapsed = now - transfer.SampleTime;
            if (sample && elapsed >= 0.25)
            {
                item.SpeedBytesPerSecond = item.BytesReceived >= transfer.SampleBytes
                    ? (item.BytesReceived - transfer.SampleBytes) / elapsed : 0;
                if (item.BytesReceived != transfer.SampleBytes) transfer.LastBytesTime = now;
                transfer.SampleBytes = item.BytesReceived;
                transfer.SampleTime = now;
            }
            if (now - transfer.LastBytesTime > 2) item.SpeedBytesPerSecond = 0;
            var state = operation.State;
            item.IsPaused = state == CoreWebView2DownloadState.Interrupted &&
                operation.InterruptReason == CoreWebView2DownloadInterruptReason.UserPaused;
            item.CanPause = state == CoreWebView2DownloadState.InProgress && !transfer.Cancelled;
            if (state == CoreWebView2DownloadState.Completed) item.Status = "已完成";
            else if (transfer.Cancelled || (state == CoreWebView2DownloadState.Interrupted &&
                operation.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled)) item.Status = "已取消";
            else if (item.IsPaused) item.Status = "暂停中";
            else if (state == CoreWebView2DownloadState.Interrupted)
                item.Status = "已中断：" + operation.InterruptReason;
            else item.Status = "进行中";
            if (state != CoreWebView2DownloadState.InProgress || transfer.Cancelled)
                item.SpeedBytesPerSecond = 0;
        }

        private static async void OnBytesChanged(Transfer transfer)
        {
            try { Update(transfer, true); }
            catch (Exception ex) { await UnavailableAsync(transfer, ex); }
        }

        private static async void OnStateChanged(Transfer transfer)
        {
            try
            {
                Update(transfer, true);
                if (transfer.Item.Status == "已完成")
                {
                    Detach(transfer);
                    transfer.Operation = null;
                    transfer.Source = null;
                }
                await SaveTerminalAsync(transfer);
            }
            catch (Exception ex) { await UnavailableAsync(transfer, ex); }
        }

        private static async Task SaveTerminalAsync(Transfer transfer)
        {
            string status = transfer.Item.Status;
            if (status == "进行中" || status == "暂停中")
            {
                transfer.SavedTerminal = null;
                return;
            }
            if (transfer.SavedTerminal == status) return;
            // The application owns serialization of concurrent persistence requests.
            await CurrentApp.SaveDownloadsAsync();
            transfer.SavedTerminal = status;
        }

        private static void Detach(Transfer transfer)
        {
            if (transfer.Detached || transfer.Operation == null) return;
            transfer.Operation.BytesReceivedChanged -= transfer.BytesHandler;
            transfer.Operation.StateChanged -= transfer.StateHandler;
            transfer.Detached = true;
        }

        private static async Task UnavailableAsync(Transfer transfer, Exception error)
        {
            transfer.Item.Status = "已中断：原标签页或下载操作不可用，请重新打开下载页面";
            transfer.Item.CanPause = false;
            transfer.Item.IsPaused = false;
            transfer.Item.SpeedBytesPerSecond = 0;
            try { Detach(transfer); }
            catch (Exception detachError) { error = new AggregateException(error, detachError); }
            transfer.Operation = null;
            transfer.Source = null;
            try { await SaveTerminalAsync(transfer); }
            catch (Exception saveError) { error = new AggregateException(error, saveError); }
            await ReportAsync("下载操作失败：" + error.Message + "\n原标签页销毁后下载可能无法继续，请重新打开原下载页面。");
        }

        // Call immediately before closing the owning WebView2. Keeping a reference to
        // CoreWebView2 does not guarantee that a transfer survives WebView2.Close().
        public static async Task NotifySourceClosedAsync(CoreWebView2 source)
        {
            foreach (var transfer in Transfers.Values.ToList())
            {
                CoreWebView2 owner;
                if (transfer.Source == null || !transfer.Source.TryGetTarget(out owner) ||
                    !ReferenceEquals(source, owner)) continue;
                try
                {
                    Update(transfer, true);
                    Detach(transfer);
                    transfer.Operation = null;
                    transfer.Source = null;
                    if (transfer.Item.Status != "已完成" && transfer.Item.Status != "已取消")
                        transfer.Item.Status = "已中断：原标签页已关闭，下载可能无法继续，请重新打开下载页面";
                    transfer.Item.CanPause = false;
                    transfer.Item.IsPaused = false;
                    transfer.Item.SpeedBytesPerSecond = 0;
                    await SaveTerminalAsync(transfer);
                }
                catch (Exception ex) { await UnavailableAsync(transfer, ex); }
            }
        }

        public static Task ShowAsync()
        {
            if (showing != null && !showing.IsCompleted) return showing;
            showing = ShowCoreAsync();
            return showing;
        }

        private static async Task ShowCoreAsync()
        {
            DispatcherTimer timer = null;
            EventHandler<object> tick = null;
            Exception failure = null;
            var completion = new TaskCompletionSource<bool>();
            try
            {
                var summary = new TextBlock { TextWrapping = TextWrapping.Wrap };
                var list = new StackPanel();
                var rows = new List<Row>();
                var panel = new StackPanel { Spacing = 12, MinWidth = 280 };
                panel.Children.Add(new TextBlock
                {
                    Text = "下载依赖原标签页。关闭标签页或应用后，下载不保证继续。重新请求原始 URL 可能需要重新登录，也可能无法重现 POST 下载。",
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(summary);
                panel.Children.Add(new ScrollViewer
                {
                    Content = list,
                    MaxHeight = 420,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                });
                Action refresh = () =>
                {
                    var items = CurrentApp.DownloadList.ToList();
                    if (rows.Count != items.Count || !rows.Select(r => r.Item).SequenceEqual(items))
                    {
                        list.Children.Clear();
                        rows.Clear();
                        foreach (var item in items)
                        {
                            var row = CreateRow(item, list);
                            rows.Add(row);
                        }
                    }
                    foreach (var row in rows) RefreshRow(row);
                    summary.Text = items.Count == 0 ? "暂无下载记录" :
                        string.Format("共 {0} 项，下载中 {1} 项，已完成 {2} 项，总速度 {3}/s", items.Count,
                            items.Count(i => i.Status == "进行中"), items.Count(i => i.Status == "已完成"),
                            FormatBytes(items.Sum(i => Math.Max(0, i.SpeedBytesPerSecond))));
                };
                refresh();
                currentDialog = new ContentDialog { Title = "下载中心", Content = panel, CloseButtonText = "关闭" };
                dialogClosed = completion;
                timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                tick = async (sender, unused) =>
                {
                    try { refresh(); }
                    catch (Exception ex)
                    {
                        timer.Stop();
                        await ReportAsync("刷新下载列表失败：" + ex.Message);
                    }
                };
                timer.Tick += tick;
                timer.Start();
                await currentDialog.ShowAsync();
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                if (timer != null)
                {
                    timer.Stop();
                    if (tick != null) timer.Tick -= tick;
                }
                currentDialog = null;
                dialogClosed = null;
                completion.TrySetResult(true);
            }
            if (failure != null) await ReportAsync("显示下载中心失败：" + failure.Message);
        }

        private static Row CreateRow(Download_List item, StackPanel list)
        {
            var row = new Row { Item = item };
            var panel = new StackPanel { Spacing = 6, Margin = new Thickness(0, 8, 0, 16) };
            panel.Children.Add(new TextBlock { Text = item.FileName ?? "下载文件", TextWrapping = TextWrapping.Wrap, FontSize = 18 });
            panel.Children.Add(new TextBlock { Text = "路径：" + item.ResultPath, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            row.Details = new TextBlock { TextWrapping = TextWrapping.Wrap };
            row.Progress = new ProgressBar { Minimum = 0, Maximum = 100 };
            panel.Children.Add(row.Details);
            panel.Children.Add(row.Progress);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Pause = ActionButton("暂停", () => ActAsync(item, "pause"));
            row.Resume = ActionButton("继续", () => ActAsync(item, "resume"));
            row.Cancel = ActionButton("取消", () => ActAsync(item, "cancel"));
            row.Retry = ActionButton("失败重试", () => ActAsync(item, "retry", row));
            buttons.Children.Add(row.Pause);
            buttons.Children.Add(row.Resume);
            buttons.Children.Add(row.Cancel);
            buttons.Children.Add(row.Retry);
            panel.Children.Add(buttons);
            row.Confirmation = new StackPanel { Spacing = 6, Visibility = Visibility.Collapsed };
            row.Confirmation.Children.Add(new TextBlock
            {
                Text = "无法续传。确认后将在原标签页重新请求原始 URL，并重新选择保存位置；可能需要重新登录，且可能无法重现 POST 请求。原标签页已关闭时请手动重新打开原下载页面。\n" + item.Uri,
                TextWrapping = TextWrapping.Wrap
            });
            row.ConfirmRetry = ActionButton("确认重新请求原始 URL", () => ActAsync(item, "navigate", row));
            row.DismissRetry = ActionButton("放弃重新请求", () =>
            {
                row.Confirmation.Visibility = Visibility.Collapsed;
                return Task.CompletedTask;
            });
            row.Confirmation.Children.Add(row.ConfirmRetry);
            row.Confirmation.Children.Add(row.DismissRetry);
            panel.Children.Add(row.Confirmation);
            list.Children.Add(panel);
            return row;
        }

        private static Button ActionButton(string label, Func<Task> action)
        {
            var button = new Button { Content = label };
            button.Click += async (sender, unused) =>
            {
                button.IsEnabled = false;
                try { await action(); }
                catch (Exception ex) { await ReportAsync("下载操作失败：" + ex.Message); }
                finally { button.IsEnabled = true; }
            };
            return button;
        }

        private static void RefreshRow(Row row)
        {
            var item = row.Item;
            Transfer transfer;
            bool known = Transfers.TryGetValue(item, out transfer);
            bool active = known && transfer.Operation != null;
            bool busy = known && transfer.Busy;
            double speed = item.SpeedBytesPerSecond;
            if (known && transfer.Clock.Elapsed.TotalSeconds - transfer.LastBytesTime > 2) speed = 0;
            row.Details.Text = string.Format("{0}\n{1} / {2}  {3}  ·  {4}/s", item.Status,
                FormatBytes(item.BytesReceived), item.TotalBytes == 0 ? "大小未知" : FormatBytes(item.TotalBytes),
                item.TotalBytes == 0 ? "" : (Math.Min(100, item.BytesReceived * 100.0 / item.TotalBytes)).ToString("F1") + "%",
                FormatBytes(speed));
            row.Progress.IsIndeterminate = item.TotalBytes == 0 && item.Status == "进行中";
            row.Progress.Value = item.TotalBytes == 0 ? 0 : Math.Min(100, item.BytesReceived * 100.0 / item.TotalBytes);
            row.Pause.IsEnabled = active && item.CanPause && !busy;
            row.Resume.IsEnabled = active && item.IsPaused && !busy;
            row.Cancel.IsEnabled = active && (item.Status == "进行中" || item.IsPaused) && !busy;
            row.Retry.IsEnabled = !busy && item.Status != "已完成" && item.Status != "进行中" && !item.IsPaused;
            row.ConfirmRetry.IsEnabled = !busy;
        }

        private static async Task ActAsync(Download_List item, string action, Row row = null)
        {
            Transfer transfer;
            Transfers.TryGetValue(item, out transfer);
            if (transfer != null && transfer.Busy) return;
            if (transfer != null) transfer.Busy = true;
            try
            {
                var operation = transfer == null ? null : transfer.Operation;
                if (action == "retry")
                {
                    if (operation != null && operation.CanResume)
                    {
                        transfer.Cancelled = false;
                        operation.Resume();
                        Update(transfer, true);
                        transfer.SavedTerminal = null;
                    }
                    else if (row != null) row.Confirmation.Visibility = Visibility.Visible;
                    return;
                }
                if (action == "navigate")
                {
                    CoreWebView2 source;
                    if (transfer == null || transfer.Source == null || !transfer.Source.TryGetTarget(out source))
                        throw new InvalidOperationException("原标签页已关闭或此记录来自上次运行。请重新打开原下载页面，重新登录后重试。");
                    Uri uri;
                    if (!Uri.TryCreate(item.Uri, UriKind.Absolute, out uri) ||
                        (uri.Scheme != "http" && uri.Scheme != "https"))
                        throw new InvalidOperationException("此下载地址不能通过 HTTP/HTTPS 重新请求，请返回原下载页面操作。");
                    source.Navigate(item.Uri);
                    if (row != null) row.Confirmation.Visibility = Visibility.Collapsed;
                    return;
                }
                if (operation == null) throw new InvalidOperationException("下载操作已不可用，请重新打开原下载页面。");
                if (action == "pause") operation.Pause();
                else if (action == "resume")
                {
                    if (!operation.CanResume) throw new InvalidOperationException("当前下载无法续传，请使用失败重试。");
                    transfer.Cancelled = false;
                    operation.Resume();
                }
                else if (action == "cancel")
                {
                    transfer.Cancelled = true;
                    operation.Cancel();
                }
                Update(transfer, true);
                await SaveTerminalAsync(transfer);
            }
            catch (Exception ex)
            {
                await ReportAsync("下载操作失败：" + ex.Message + "\n关闭原标签页后下载不保证继续。");
            }
            finally { if (transfer != null) transfer.Busy = false; }
        }

        private static string FormatBytes(double bytes)
        {
            if (double.IsNaN(bytes) || double.IsInfinity(bytes) || bytes < 0) bytes = 0;
            string[] units = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
            int unit = 0;
            while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
            return bytes.ToString(unit == 0 ? "F0" : "F1") + " " + units[unit];
        }

        private static async Task ReportAsync(string message)
        {
            try
            {
                // UWP permits only one ContentDialog at a time. Close our dialog
                // and let its finally stop the timer before showing App's error UI.
                var closed = dialogClosed;
                if (currentDialog != null)
                {
                    currentDialog.Hide();
                    if (closed != null) await closed.Task;
                }
                await App.ShowErrorAsync(message);
            }
            catch (Exception ex)
            {
                // App.ShowErrorAsync itself may be unavailable during window teardown.
                Debug.WriteLine(message + "\n" + ex);
            }
        }
    }
}
