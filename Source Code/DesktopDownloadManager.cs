using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Chaoguang.Desktop.Cef;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Windows.Foundation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace Chaoguang.Desktop;

public sealed class DesktopDownloadItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler PropertyChanged;
    private string status;
    private ulong received, total;
    private double speed;
    public string FileName { get; set; }
    public string Uri { get; set; }
    public string ResultPath { get; set; }
    public ulong BytesReceived { get => received; set { received = value; Changed(nameof(BytesReceived)); Changed(nameof(DisplayProgress)); Changed(nameof(ProgressValue)); Changed(nameof(IsProgressIndeterminate)); Changed(nameof(IsCompleted)); Changed(nameof(AccentBrush)); } }
    public ulong TotalBytes { get => total; set { total = value; Changed(nameof(TotalBytes)); Changed(nameof(DisplayProgress)); Changed(nameof(ProgressValue)); Changed(nameof(IsProgressIndeterminate)); Changed(nameof(IsCompleted)); Changed(nameof(AccentBrush)); } }
    public double SpeedBytesPerSecond { get => speed; set { speed = value; Changed(nameof(DisplaySpeed)); } }
    public string Status { get => status; set { status = value; Changed(nameof(Status)); Changed(nameof(ProgressVisible)); Changed(nameof(IsProgressIndeterminate)); Changed(nameof(IsCompleted)); Changed(nameof(BarVisible)); Changed(nameof(AccentBrush)); } }
    private bool canPause, isPaused;
    public bool CanPause { get => canPause; set { canPause = value; Changed(nameof(CanPause)); } }
    public bool IsPaused { get => isPaused; set { isPaused = value; Changed(nameof(IsPaused)); } }
    public string DisplayProgress => TotalBytes > 0 ? (BytesReceived * 100.0 / TotalBytes).ToString("F1") + "%" : (BytesReceived / 1024.0).ToString("F1") + " KB";
    public string DisplaySpeed => (SpeedBytesPerSecond / 1024.0).ToString("F1") + " KB/s";

    [System.Text.Json.Serialization.JsonIgnore]
    public double ProgressValue => TotalBytes > 0 ? Math.Min(100.0, BytesReceived * 100.0 / TotalBytes) : 0.0;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsProgressIndeterminate => TotalBytes <= 0 && Status == "进行中";
    [System.Text.Json.Serialization.JsonIgnore]
    public Visibility ProgressVisible => (Status == "进行中" || Status == "暂停中") ? Visibility.Visible : Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCompleted => Status == "已完成" || (TotalBytes > 0 && BytesReceived >= TotalBytes);
    [System.Text.Json.Serialization.JsonIgnore]
    public Visibility BarVisible => (Status == "进行中" || Status == "暂停中" || Status == "已完成") ? Visibility.Visible : Visibility.Collapsed;
    [System.Text.Json.Serialization.JsonIgnore]
    public Microsoft.UI.Xaml.Media.Brush AccentBrush => IsCompleted
        ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Green)
        : new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 47, 123, 255));

    private void Changed(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

internal static class DownloadManager
{
    private sealed class Transfer
    {
        public CoreWebView2DownloadOperation Operation;
        public CoreWebView2 Owner;
        public DesktopDownloadItem Item;
        public bool Paused, Cancelled, FinishedNotified;
        public long LastBytes;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public TypedEventHandler<CoreWebView2DownloadOperation, object> ProgressHandler, StateHandler;
    }
    private static readonly Dictionary<DesktopDownloadItem, Transfer> transfers = new();
    private static readonly SemaphoreSlim pickerGate = new(1, 1);
    public static ObservableCollection<DesktopDownloadItem> Items { get; } = new();
    /// <summary>下载到达终态（完成/中断，不含用户主动取消）时触发，用于应用内通知。</summary>
    public static event Action<DesktopDownloadItem> DownloadFinished;
    public static void RaiseDownloadFinished(DesktopDownloadItem item)
    {
        try { DownloadFinished?.Invoke(item); } catch { }
        _ = SaveAsync();
    }
    /// <summary>每次下载前弹窗选择保存位置。</summary>
    public static bool AskEachTime { get; set; } = true;
    /// <summary>未询问时使用的固定下载目录；为空则使用系统“下载”文件夹。</summary>
    public static string DefaultFolder { get; set; } = "";
    private static string DataPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "downloads.json");

    private static readonly Dictionary<CoreWebView2, Action> deferredClosures = new();
    public static bool DeferClose(CoreWebView2 owner, Action close)
    {
        if (!transfers.Values.Any(transfer => transfer.Owner == owner)) return false;
        deferredClosures[owner] = close;
        return true;
    }

    public static bool HasActive(CoreWebView2 owner) => transfers.Values.Any(transfer => transfer.Owner == owner);

    public static async Task LoadAsync()
    {
        try
        {
            if (!File.Exists(DataPath)) return;
            var items = System.Text.Json.JsonSerializer.Deserialize<List<DesktopDownloadItem>>(await File.ReadAllTextAsync(DataPath));
            Items.Clear();
            foreach (var item in items ?? new()) Items.Add(item);
        }
        catch (Exception ex) { Debug.WriteLine("读取下载列表失败：" + ex); }
    }

    public static async Task SaveAsync()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DataPath));
            string json = System.Text.Json.JsonSerializer.Serialize(Items.Where(item => item.Status != "进行中" && item.Status != "暂停中"));
            string temporary = DataPath + ".tmp";
            await File.WriteAllTextAsync(temporary, json);
            if (File.Exists(DataPath)) File.Replace(temporary, DataPath, null); else File.Move(temporary, DataPath);
        }
        catch (Exception ex) { Debug.WriteLine("保存下载列表失败：" + ex); }
    }

    public static async void Starting(CoreWebView2 sender, CoreWebView2DownloadStartingEventArgs args)
    {
        var deferral = args.GetDeferral();
        args.Handled = true;
        bool locked = false;
        try
        {
            await pickerGate.WaitAsync(); locked = true;
            string suggestedName = Path.GetFileName(args.ResultFilePath);
            if (string.IsNullOrWhiteSpace(suggestedName)) suggestedName = "download";
            string extension = Path.GetExtension(suggestedName);
            if (string.IsNullOrEmpty(extension) || extension.Length > 10) extension = ".download";
            string savedPath;
            if (AskEachTime)
            {
                var picker = new FileSavePicker { SuggestedFileName = suggestedName, SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeChoices.Add("下载文件", new List<string> { extension });
                InitializeWithWindow.Initialize(picker, App.CurrentWindowHandle);
                var file = await picker.PickSaveFileAsync();
                if (file == null) { args.Cancel = true; return; }
                savedPath = file.Path;
            }
            else
            {
                string folder = string.IsNullOrWhiteSpace(DefaultFolder) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads") : DefaultFolder;
                Directory.CreateDirectory(folder);
                string candidate = Path.Combine(folder, suggestedName);
                for (int index = 2; File.Exists(candidate) && index < 10000; index++)
                    candidate = Path.Combine(folder, Path.GetFileNameWithoutExtension(suggestedName) + " (" + index + ")" + extension);
                savedPath = candidate;
            }
            // 多线程加速：http(s) 且服务器支持 Range 时，取消 WebView2 原生下载并交给并行引擎；否则回退原生。
            if (ParallelDownloader.IsHttp(args.DownloadOperation?.Uri))
            {
                try
                {
                    string dlUrl = args.DownloadOperation.Uri;
                    string cookie = await ParallelDownloader.GetCookieHeaderAsync(sender, dlUrl);
                    var probe = await ParallelDownloader.ProbeAsync(dlUrl, cookie);
                    if (probe != null && probe.SupportsRanges && probe.TotalBytes > 0)
                    {
                        args.Cancel = true;
                        var pitem = new DesktopDownloadItem { FileName = Path.GetFileName(savedPath), Uri = dlUrl, ResultPath = savedPath, Status = "进行中", CanPause = true };
                        Items.Insert(0, pitem);
                        _ = ParallelDownloader.RunAsync(pitem, dlUrl, savedPath, cookie, sender?.Source, probe.TotalBytes, MainWindow.Current?.DispatcherQueue, probe);
                        return;
                    }
                }
                catch { /* 探测或接管失败：回退到 WebView2 原生下载 */ }
            }
            args.ResultFilePath = savedPath;
            var item = new DesktopDownloadItem { FileName = Path.GetFileName(savedPath), Uri = args.DownloadOperation.Uri, ResultPath = savedPath, Status = "进行中", CanPause = true };
            var transfer = new Transfer { Owner = sender, Operation = args.DownloadOperation, Item = item };
            transfer.ProgressHandler = (_, _) => Update(transfer);
            transfer.StateHandler = (_, _) => Update(transfer);
            transfers.Add(item, transfer); Items.Insert(0, item);
            transfer.Operation.BytesReceivedChanged += transfer.ProgressHandler;
            transfer.Operation.StateChanged += transfer.StateHandler;
            Update(transfer);
        }
        catch (Exception ex) { args.Cancel = true; await MainWindow.Current?.ShowMessageAsync("下载启动失败", ex.Message); }
        finally { if (locked) pickerGate.Release(); deferral.Complete(); }
    }

    private static async void Update(Transfer transfer)
    {
        try
        {
            var op = transfer.Operation; var item = transfer.Item;
            ulong bytes = op.BytesReceived;
            item.BytesReceived = bytes; item.TotalBytes = op.TotalBytesToReceive;
            if (transfer.Clock.ElapsedMilliseconds >= 400) { item.SpeedBytesPerSecond = Math.Max(0, (long)bytes - transfer.LastBytes) / transfer.Clock.Elapsed.TotalSeconds; transfer.LastBytes = (long)bytes; transfer.Clock.Restart(); }
            item.IsPaused = transfer.Paused; item.CanPause = op.State == CoreWebView2DownloadState.InProgress && !transfer.Paused;
            item.Status = op.State == CoreWebView2DownloadState.Completed ? "已完成" : transfer.Cancelled ? "已取消" : transfer.Paused ? "暂停中" : op.State == CoreWebView2DownloadState.Interrupted ? "已中断：" + op.InterruptReason : "进行中";
            if (item.Status != "进行中") item.SpeedBytesPerSecond = 0;
            bool terminal = op.State == CoreWebView2DownloadState.Completed || op.State == CoreWebView2DownloadState.Interrupted || transfer.Cancelled;
            if (terminal && !transfer.FinishedNotified)
            {
                transfer.FinishedNotified = true;
                bool notify = op.State == CoreWebView2DownloadState.Completed || (op.State == CoreWebView2DownloadState.Interrupted && !transfer.Cancelled);
                op.BytesReceivedChanged -= transfer.ProgressHandler; op.StateChanged -= transfer.StateHandler; transfers.Remove(item);
                if (!transfers.Values.Any(other => other.Owner == transfer.Owner) && deferredClosures.Remove(transfer.Owner, out var close)) close();
                if (notify) { try { DownloadFinished?.Invoke(item); } catch { } }
            }
            if (item.Status != "进行中" && item.Status != "暂停中") await SaveAsync();
        }
        catch (Exception ex) { Debug.WriteLine("更新下载失败：" + ex); }
    }
    public static void Pause(DesktopDownloadItem item) { if (ParallelDownloader.TryPause(item)) return; if (item != null && transfers.TryGetValue(item, out var t)) { try { t.Paused = true; t.Operation.Pause(); Update(t); } catch (Exception ex) { _ = MainWindow.Current?.ShowMessageAsync("暂停失败", ex.Message); } } }
    public static void Resume(DesktopDownloadItem item) { if (ParallelDownloader.TryResume(item)) return; if (item != null && transfers.TryGetValue(item, out var t)) { try { if (!t.Operation.CanResume) { item.Status = "当前任务不可恢复"; return; } t.Paused = false; t.Clock.Restart(); t.LastBytes = (long)t.Operation.BytesReceived; t.Operation.Resume(); Update(t); } catch (Exception ex) { _ = MainWindow.Current?.ShowMessageAsync("恢复失败", ex.Message); } } }
    public static void Cancel(DesktopDownloadItem item) { if (ParallelDownloader.TryCancel(item)) return; if (item != null && transfers.TryGetValue(item, out var t)) { try { t.Cancelled = true; t.Operation.Cancel(); Update(t); } catch (Exception ex) { _ = MainWindow.Current?.ShowMessageAsync("取消失败", ex.Message); } } }

    // 删除下载记录：进行中的任务先取消（原生下载 / 并行下载各走各的取消通道）；已落盘文件不会被删除。
    public static void DeleteRecord(DesktopDownloadItem item)
    {
        if (item == null) return;
        try
        {
            if (transfers.TryGetValue(item, out var t))
            {
                try { t.Cancelled = true; t.Operation.Cancel(); } catch { }
            }
            else
            {
                ParallelDownloader.TryCancel(item);
            }
        }
        catch { }
        Items.Remove(item);
        _ = SaveAsync();
    }

    // 清空已完成/已取消/失败的历史下载记录，不影响进行中的任务与已落盘文件。
    public static int ClearCompletedRecords()
    {
        int removed = 0;
        try
        {
            foreach (var item in Items.Where(i => i.ProgressVisible == Visibility.Collapsed).ToArray())
            {
                Items.Remove(item);
                removed++;
            }
            if (removed > 0) _ = SaveAsync();
        }
        catch (Exception ex) { Debug.WriteLine("清空下载记录失败：" + ex); }
        return removed;
    }

    // 供扩展 chrome.browsingData.remove({ downloads: true }) 清理下载记录；不删除已落盘文件。
    public static void ClearHistory()
    {
        try
        {
            foreach (var item in Items.ToArray())
            {
                if (transfers.TryGetValue(item, out var t))
                {
                    try { t.Cancelled = true; t.Operation.Cancel(); } catch { }
                }
                else
                {
                    ParallelDownloader.TryCancel(item);
                }
            }
            Items.Clear();
            _ = SaveAsync();
        }
        catch (Exception ex) { Debug.WriteLine("清除下载记录失败：" + ex); }
    }

    public static object[] GetHistoryItems(string query, int maxResults)
    {
        try
        {
            string q = (query ?? "").Trim();
            return Items.Where(i => string.IsNullOrEmpty(q) ||
                                    (i.FileName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                    (i.Uri ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(Math.Clamp(maxResults <= 0 ? 100 : maxResults, 1, 1000))
                .Select(i => (object)new Dictionary<string, object>
                {
                    ["id"] = i.GetHashCode(),
                    ["filename"] = i.FileName ?? "",
                    ["url"] = i.Uri ?? "",
                    ["totalBytes"] = i.TotalBytes,
                    ["bytesReceived"] = i.BytesReceived,
                    ["state"] = i.Status == "已完成" ? "complete" : i.Status == "已取消" ? "interrupted" : "in_progress",
                    ["startTime"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }).ToArray();
        }
        catch { return Array.Empty<object>(); }
    }
}
