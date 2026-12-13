using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Edge18.Desktop;

// 多线程分块下载引擎：8 线程 Range 并行、暂停/继续/取消、分块落盘与合并、实时速度/进度。
// 服务器不支持 Range 时自动回退为单线程流；普通网页下载仍由 WebView2 原生通道兜底。
public sealed class ParallelControl
{
    public CancellationTokenSource Cts = new();
    public ManualResetEventSlim PauseGate = new(true); // Set=运行，Reset=暂停
    public volatile bool Paused;
    public long TotalBytes;
    public long ReceivedBytes;
}

public static class ParallelDownloader
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = true
    })
    { Timeout = TimeSpan.FromMinutes(30) };

    private static readonly ConcurrentDictionary<DesktopDownloadItem, ParallelControl> controls = new();
    private const int ChunkCount = 8;

    public sealed class ProbeResult
    {
        public bool SupportsRanges;
        public long TotalBytes;
    }

    public static bool IsParallelItem(DesktopDownloadItem item) => item != null && controls.ContainsKey(item);

    public static bool IsHttp(Uri uri) =>
        uri != null && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public static bool IsHttp(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && IsHttp(u);

    public static bool TryPause(DesktopDownloadItem item)
    {
        if (item == null || !controls.TryGetValue(item, out var c)) return false;
        if (c.Cts.IsCancellationRequested) return true;
        c.Paused = true;
        try { c.PauseGate.Reset(); } catch { }
        item.IsPaused = true;
        item.CanPause = false;
        item.Status = "暂停中";
        return true;
    }

    public static bool TryResume(DesktopDownloadItem item)
    {
        if (item == null || !controls.TryGetValue(item, out var c)) return false;
        c.Paused = false;
        item.IsPaused = false;
        item.CanPause = true;
        item.Status = "进行中";
        try { c.PauseGate.Set(); } catch { }
        return true;
    }

    public static bool TryCancel(DesktopDownloadItem item)
    {
        if (item == null || !controls.TryGetValue(item, out var c)) return false;
        try { c.PauseGate.Set(); c.Cts.Cancel(); } catch { }
        return true;
    }

    public static async Task<string> GetCookieHeaderAsync(CoreWebView2 core, string url)
    {
        try
        {
            if (core == null || string.IsNullOrEmpty(url)) return "";
            var cookies = await core.CookieManager.GetCookiesAsync(url);
            if (cookies == null || cookies.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var ck in cookies)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(ck.Name).Append('=').Append(ck.Value);
            }
            return sb.ToString();
        }
        catch { return ""; }
    }

    // 用一个 bytes=0-0 的 Range 请求探测总长度与是否支持分块；只读响应头即释放，不下载正文。
    public static async Task<ProbeResult> ProbeAsync(string url, string cookie)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
        req.Headers.Range = new RangeHeaderValue(0, 0);
        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        long? full = resp.Content.Headers.ContentRange?.Length;
        long? len = resp.Content.Headers.ContentLength;
        bool acceptRanges = resp.Headers.AcceptRanges != null && resp.Headers.AcceptRanges.Contains("bytes");

        if (resp.StatusCode == HttpStatusCode.PartialContent && full.HasValue && full.Value > 0)
            return new ProbeResult { SupportsRanges = true, TotalBytes = full.Value };
        if (full.HasValue && full.Value > 0)
            return new ProbeResult { SupportsRanges = acceptRanges, TotalBytes = full.Value };
        if (len.HasValue && len.Value > 0)
            return new ProbeResult { SupportsRanges = false, TotalBytes = len.Value };
        return null;
    }

    private static void Post(Microsoft.UI.Dispatching.DispatcherQueue dq, Action a)
    {
        if (dq != null) { try { dq.TryEnqueue(() => { try { a(); } catch { } }); } catch { } }
        else { try { a(); } catch { } }
    }

    public static async Task RunAsync(
        DesktopDownloadItem item, string url, string finalPath, string cookie,
        string referer, long knownTotal, Microsoft.UI.Dispatching.DispatcherQueue dq,
        ProbeResult preprobe = null)
    {
        var ctl = new ParallelControl();
        controls[item] = ctl;
        Post(dq, () =>
        {
            item.Status = "进行中";
            item.CanPause = true;
            item.IsPaused = false;
            item.BytesReceived = 0;
            item.TotalBytes = (ulong)Math.Max(0, knownTotal);
        });

        bool notify = false;
        try
        {
            var probe = preprobe ?? await ProbeAsync(url, cookie);
            bool multi = probe != null && probe.SupportsRanges && probe.TotalBytes > 0;
            long total = (probe != null && probe.TotalBytes > 0) ? probe.TotalBytes : knownTotal;
            ctl.TotalBytes = total;
            if (total > 0) Post(dq, () => item.TotalBytes = (ulong)total);

            if (multi)
                await DownloadChunksAsync(ctl, url, finalPath, cookie, referer, total, item, dq);
            else
                await DownloadSingleAsync(ctl, url, finalPath, cookie, referer, item, dq);

            if (ctl.Cts.IsCancellationRequested)
            {
                TryDeleteParts(finalPath);
                Post(dq, () => { item.Status = "已取消"; item.CanPause = false; item.IsPaused = false; });
            }
            else
            {
                Post(dq, () =>
                {
                    item.BytesReceived = (ulong)ctl.ReceivedBytes;
                    item.Status = "已完成";
                    item.CanPause = false;
                    item.IsPaused = false;
                    item.SpeedBytesPerSecond = 0;
                });
                notify = true;
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteParts(finalPath);
            Post(dq, () => { item.Status = "已取消"; item.CanPause = false; item.IsPaused = false; });
        }
        catch (Exception ex)
        {
            Post(dq, () => { item.Status = "已中断：" + ex.Message; item.CanPause = true; item.IsPaused = false; });
            notify = true;
        }
        finally
        {
            controls.TryRemove(item, out _);
            bool shouldNotify = notify;
            // 状态更新与终态通知排到同一 UI 队列，保证 toast 读取到的 Status 已更新。
            Post(dq, () =>
            {
                if (shouldNotify) DownloadManager.RaiseDownloadFinished(item);
                else _ = DownloadManager.SaveAsync();
            });
        }
    }

    private static async Task DownloadChunksAsync(
        ParallelControl ctl, string url, string finalPath, string cookie, string referer,
        long total, DesktopDownloadItem item, Microsoft.UI.Dispatching.DispatcherQueue dq)
    {
        var chunks = new List<(long Start, long End, string Part)>();
        long chunkSize = total / ChunkCount;
        for (int i = 0; i < ChunkCount; i++)
        {
            long start = i * chunkSize;
            long end = (i == ChunkCount - 1) ? total - 1 : (start + chunkSize - 1);
            if (start > end) continue;
            chunks.Add((start, end, finalPath + ".part" + i));
        }
        if (chunks.Count == 0) throw new IOException("文件长度无效，无法分块下载。");

        var clock = Stopwatch.StartNew();
        long lastBytes = 0;
        var timer = new Timer(_ =>
        {
            try
            {
                long received = ctl.ReceivedBytes;
                long prev = Interlocked.Exchange(ref lastBytes, received);
                double elapsed = clock.Elapsed.TotalSeconds;
                clock.Restart();
                double speed = elapsed > 0 ? Math.Max(0, (received - prev) / elapsed) : 0;
                Post(dq, () =>
                {
                    item.BytesReceived = (ulong)received;
                    item.TotalBytes = (ulong)total;
                    item.SpeedBytesPerSecond = speed;
                });
            }
            catch { }
        }, null, 250, 250);

        try
        {
            var tasks = new List<Task>();
            foreach (var ch in chunks)
            {
                var (start, end, part) = ch;
                tasks.Add(Task.Run(async () =>
                {
                    long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
                    long pos = start + existing;
                    if (pos > end) return; // 该分块已完成
                    byte[] buffer = new byte[64 * 1024];

                    while (pos <= end)
                    {
                        ctl.Cts.Token.ThrowIfCancellationRequested();
                        ctl.PauseGate.Wait(ctl.Cts.Token);
                        try
                        {
                            using var req = new HttpRequestMessage(HttpMethod.Get, url);
                            if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
                            if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);
                            req.Headers.Range = new RangeHeaderValue(pos, end);

                            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctl.Cts.Token);
                            if (resp.StatusCode != HttpStatusCode.PartialContent)
                                throw new IOException("服务器未返回分块数据 (" + (int)resp.StatusCode + ")");

                            using var src = await resp.Content.ReadAsStreamAsync(ctl.Cts.Token);
                            using var fs = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.Read);
                            int read;
                            while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ctl.Cts.Token)) > 0)
                            {
                                ctl.Cts.Token.ThrowIfCancellationRequested();
                                ctl.PauseGate.Wait(ctl.Cts.Token);
                                await fs.WriteAsync(buffer.AsMemory(0, read), ctl.Cts.Token);
                                await fs.FlushAsync(ctl.Cts.Token);
                                pos += read;
                                Interlocked.Add(ref ctl.ReceivedBytes, read);
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception) when (ctl.Cts.IsCancellationRequested) { throw new OperationCanceledException(); }
                        catch (Exception)
                        {
                            if (ctl.Cts.IsCancellationRequested) throw new OperationCanceledException();
                            try { await Task.Delay(500, ctl.Cts.Token); }
                            catch (OperationCanceledException) { throw; }
                            // 网络中断：pos 与已刷盘分块长度一致，下一轮按 Range 从当前位置续传。
                        }
                    }
                }, ctl.Cts.Token));
            }
            await Task.WhenAll(tasks);
        }
        finally { timer.Dispose(); }

        using (var output = new FileStream(finalPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            foreach (var ch in chunks)
            {
                using var input = new FileStream(ch.Part, FileMode.Open, FileAccess.Read, FileShare.Read);
                await input.CopyToAsync(output);
            }
            await output.FlushAsync();
        }
        foreach (var ch in chunks) { try { File.Delete(ch.Part); } catch { } }
    }

    private static async Task DownloadSingleAsync(
        ParallelControl ctl, string url, string finalPath, string cookie, string referer,
        DesktopDownloadItem item, Microsoft.UI.Dispatching.DispatcherQueue dq)
    {
        string temp = finalPath + ".single";
        var clock = Stopwatch.StartNew();
        long lastBytes = 0;
        var timer = new Timer(_ =>
        {
            try
            {
                long received = ctl.ReceivedBytes;
                long prev = Interlocked.Exchange(ref lastBytes, received);
                double elapsed = clock.Elapsed.TotalSeconds;
                clock.Restart();
                double speed = elapsed > 0 ? Math.Max(0, (received - prev) / elapsed) : 0;
                Post(dq, () =>
                {
                    item.BytesReceived = (ulong)received;
                    item.SpeedBytesPerSecond = speed;
                });
            }
            catch { }
        }, null, 250, 250);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(cookie)) req.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (!string.IsNullOrEmpty(referer)) req.Headers.TryAddWithoutValidation("Referer", referer);

            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctl.Cts.Token);
            if (resp.StatusCode != HttpStatusCode.OK)
                throw new IOException("下载失败 (" + (int)resp.StatusCode + ")");

            using var src = await resp.Content.ReadAsStreamAsync(ctl.Cts.Token);
            using var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.Read);
            byte[] buffer = new byte[64 * 1024];
            int read;
            while ((read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ctl.Cts.Token)) > 0)
            {
                ctl.Cts.Token.ThrowIfCancellationRequested();
                ctl.PauseGate.Wait(ctl.Cts.Token);
                await fs.WriteAsync(buffer.AsMemory(0, read), ctl.Cts.Token);
                await fs.FlushAsync(ctl.Cts.Token);
                Interlocked.Add(ref ctl.ReceivedBytes, read);
            }
        }
        finally { timer.Dispose(); }

        if (ctl.Cts.IsCancellationRequested)
        {
            try { File.Delete(temp); } catch { }
            return;
        }
        File.Move(temp, finalPath, overwrite: true);
    }

    private static void TryDeleteParts(string finalPath)
    {
        try
        {
            string dir = Path.GetDirectoryName(finalPath);
            if (string.IsNullOrEmpty(dir)) dir = ".";
            string name = Path.GetFileName(finalPath);
            foreach (var f in Directory.GetFiles(dir, name + ".part*")) { try { File.Delete(f); } catch { } }
            try { File.Delete(finalPath + ".single"); } catch { }
        }
        catch { }
    }
}

// 主窗口：新建多线程下载任务入口（更多菜单）。
public sealed partial class MainWindow
{
    private async void ParallelDownload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var urlBox = new TextBox { PlaceholderText = "粘贴 http(s) 下载链接" };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = "多线程下载：最多 8 个分块并行，支持暂停 / 继续 / 取消与分块续传；服务器不支持 Range 时自动单线程。也可直接点击网页下载链接，支持时会自动加速。",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(urlBox);

            var dlg = new ContentDialog
            {
                XamlRoot = PageArea?.XamlRoot ?? Tabs.XamlRoot,
                Title = "新建多线程下载",
                Content = panel,
                PrimaryButtonText = "开始下载",
                CloseButtonText = "取消"
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

            string url = urlBox.Text?.Trim();
            if (!ParallelDownloader.IsHttp(url)) { Status.Text = "请输入有效的 http(s) 下载链接。"; return; }
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;

            string suggested = Path.GetFileName(uri.AbsolutePath);
            if (string.IsNullOrWhiteSpace(suggested)) suggested = "download";
            string ext = Path.GetExtension(suggested);
            if (string.IsNullOrEmpty(ext) || ext.Length > 10) ext = ".download";

            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedFileName = suggested,
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads
            };
            picker.FileTypeChoices.Add("下载文件", new List<string> { ext });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.CurrentWindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            var core = Browser?.CoreWebView2;
            var item = new DesktopDownloadItem
            {
                FileName = Path.GetFileName(file.Path),
                Uri = url,
                ResultPath = file.Path,
                Status = "进行中",
                CanPause = true
            };
            DownloadManager.Items.Insert(0, item);
            string cookie = await ParallelDownloader.GetCookieHeaderAsync(core, url);
            _ = ParallelDownloader.RunAsync(item, url, file.Path, cookie, core?.Source, 0, DispatcherQueue);
            ShowDownloadBubble(DownloadButton);
        }
        catch (Exception ex)
        {
            Status.Text = "多线程下载失败：" + ex.Message;
        }
    }
}
