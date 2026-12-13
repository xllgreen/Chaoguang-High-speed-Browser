using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Edge18.Desktop;

// ===================== WebDAV 同步配置 =====================
internal sealed class SyncConfig
{
    public string WebDavUrl { get; set; } = "https://dav.jianguoyun.com/dav/";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string RemotePath { get; set; } = "ChaoguangBrowser/config.json";
}

internal static class SyncStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string FilePath => Path.Combine(Dir, "sync.json");

    public static SyncConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var c = JsonSerializer.Deserialize<SyncConfig>(File.ReadAllText(FilePath));
                if (c != null) return c;
            }
        }
        catch { }
        return new SyncConfig();
    }

    public static void Save(SyncConfig c)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(c)); }
        catch (Exception ex) { AppLog.Write("SYNC", "保存设置失败：" + ex.Message); }
    }
}

internal static class WebDavClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static string BuildUrl(SyncConfig c) =>
        c.WebDavUrl.TrimEnd('/') + "/" + (c.RemotePath ?? "").TrimStart('/');

    private static string Basic(SyncConfig c) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(c.User + ":" + c.Password));

    public static async Task UploadAsync(SyncConfig c, string json, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, BuildUrl(c));
        req.Headers.TryAddWithoutValidation("Authorization", "Basic " + Basic(c));
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("WebDAV 上传失败：" + (int)resp.StatusCode + " " + resp.ReasonPhrase + "。坚果云请使用“应用密码”，并确认远程目录已存在。");
    }

    public static async Task<string> DownloadAsync(SyncConfig c, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BuildUrl(c));
        req.Headers.TryAddWithoutValidation("Authorization", "Basic " + Basic(c));
        using var resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("远程配置不存在（还没有成功上传过）。");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException("WebDAV 下载失败：" + (int)resp.StatusCode + " " + resp.ReasonPhrase);
        return await resp.Content.ReadAsStringAsync(ct);
    }
}

// ===================== 局域网快传（原始 TcpListener，无需 urlacl/管理员） =====================
internal sealed class LanSharedFile
{
    public string Name = "";
    public string Path = "";
    public long Size;
}

internal static class LanTransfer
{
    private static TcpListener listener;
    private static CancellationTokenSource cts;
    public static int Port { get; private set; } = 8765;
    public static bool IsRunning => listener != null;
    public static string LanIp { get; private set; } = "127.0.0.1";
    public static List<LanSharedFile> Shares { get; } = new();

    public static string GetLanIp()
    {
        try
        {
            foreach (var hn in NetworkInformation.GetHostNames())
            {
                if (hn.Type == HostNameType.Ipv4)
                {
                    string ip = hn.CanonicalName;
                    if (!string.IsNullOrEmpty(ip) && !ip.StartsWith("127.") && ip != "0.0.0.0") return ip;
                }
            }
        }
        catch { }
        return "127.0.0.1";
    }

    public static void Start(int port = 8765)
    {
        if (IsRunning) return;
        Port = port;
        LanIp = GetLanIp();
        cts = new CancellationTokenSource();
        listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        _ = Task.Run(AcceptLoopAsync);
        AppLog.Write("LAN", "快传服务启动：http://" + LanIp + ":" + Port + "/");
    }

    public static void Stop()
    {
        try { cts?.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        listener = null;
    }

    private static async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private static int IndexOfHeaderEnd(byte[] d)
    {
        for (int i = 0; i + 3 < d.Length; i++)
            if (d[i] == 13 && d[i + 1] == 10 && d[i + 2] == 13 && d[i + 3] == 10) return i;
        return -1;
    }

    private static async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                var ns = client.GetStream();
                var ms = new MemoryStream();
                var buf = new byte[8192];
                int headerEnd = -1;
                while (headerEnd < 0 && ms.Length < 65536)
                {
                    int n = await ns.ReadAsync(buf, cts?.Token ?? default);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    headerEnd = IndexOfHeaderEnd(ms.ToArray());
                }
                if (headerEnd < 0) return;

                byte[] data = ms.ToArray();
                string headerText = Encoding.UTF8.GetString(data, 0, headerEnd);
                int bodyStart = headerEnd + 4;
                var lines = headerText.Replace("\r\n", "\n").Split('\n');
                var req = lines[0].Split(' ');
                string method = req.Length > 0 ? req[0] : "GET";
                string rawPath = req.Length > 1 ? req[1] : "/";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int idx = lines[i].IndexOf(':');
                    if (idx > 0) headers[lines[i].Substring(0, idx).Trim()] = lines[i].Substring(idx + 1).Trim();
                }
                long contentLength = 0;
                if (headers.TryGetValue("Content-Length", out var cl)) long.TryParse(cl, out contentLength);

                int have = data.Length - bodyStart;
                while (have < contentLength)
                {
                    int n = await ns.ReadAsync(buf, cts?.Token ?? default);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    have += n;
                }
                byte[] body = Array.Empty<byte>();
                if (contentLength > 0)
                {
                    byte[] all = ms.ToArray();
                    int len = (int)Math.Min(contentLength, all.Length - bodyStart);
                    if (len > 0) { body = new byte[len]; Array.Copy(all, bodyStart, body, 0, len); }
                }

                await RouteAsync(ns, method, rawPath, headers, body);
            }
        }
        catch { try { client.Close(); } catch { } }
    }

    private static string SanitizeName(string n)
    {
        if (string.IsNullOrWhiteSpace(n)) n = "upload.bin";
        n = n.Replace('\\', '_').Replace('/', '_');
        foreach (char c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        n = n.Trim();
        if (n.Length == 0) n = "upload.bin";
        if (n.Length > 120) n = n.Substring(n.Length - 120);
        return n;
    }

    private static string EnsureUnique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path);
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        for (int i = 1; i < 1000; i++)
        {
            string candidate = Path.Combine(dir, name + " (" + i + ")" + ext);
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ext);
    }

    private const string PageTemplate = @"<!doctype html><html><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>晁光快传</title></head><body style='font-family:sans-serif;max-width:580px;margin:24px auto;padding:0 14px;color:#222;'>
<h2>晁光高速浏览器 · 局域网快传</h2>
<p>电脑分享的文件：</p>
__LIST__
<h3>发送文件到电脑</h3>
<input type='file' id='f' multiple><button onclick='up()'>发送到电脑</button>
<p id='st' style='color:#5b2d9e;'></p>
<script>
async function up(){
 var fs=document.getElementById('f').files; var st=document.getElementById('st');
 for(const file of fs){ st.textContent='正在上传 '+file.name+' …'; await fetch('/upload?name='+encodeURIComponent(file.name),{method:'POST',body:file}); }
 st.textContent='完成，已保存到电脑的“下载”文件夹。'; document.getElementById('f').value='';
}
</script>
</body></html>";

    private static async Task RouteAsync(NetworkStream ns, string method, string rawPath, Dictionary<string, string> headers, byte[] body)
    {
        string path = rawPath, query = "";
        int qi = rawPath.IndexOf('?');
        if (qi >= 0) { path = rawPath.Substring(0, qi); query = rawPath.Substring(qi + 1); }

        if (method == "GET" && (path == "/" || path == "/index.html"))
        {
            string listHtml;
            if (Shares.Count == 0)
                listHtml = "<p style='color:#888;'>还没有分享文件。在电脑端点“选择要分享的文件”。</p>";
            else
            {
                var items = Shares.Select((f, i) =>
                    "<li><a href='/d/" + i + "'>" + WebUtility.HtmlEncode(f.Name) + "</a> (" + f.Size + " bytes)</li>");
                listHtml = "<ul>" + string.Join("", items) + "</ul>";
            }
            string html = PageTemplate.Replace("__LIST__", listHtml);
            await WriteResponse(ns, 200, "OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(html));
            return;
        }

        if (method == "GET" && path.StartsWith("/d/"))
        {
            if (int.TryParse(path.Substring(3), out int idx) && idx >= 0 && idx < Shares.Count)
            {
                var f = Shares[idx];
                if (File.Exists(f.Path))
                {
                    byte[] bytes = await File.ReadAllBytesAsync(f.Path);
                    string cd = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(f.Name);
                    await WriteResponse(ns, 200, "OK", "application/octet-stream", bytes,
                        new Dictionary<string, string> { ["Content-Disposition"] = cd });
                    return;
                }
            }
            await WriteResponse(ns, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("404"));
            return;
        }

        if (method == "POST" && path == "/upload")
        {
            string name = null;
            foreach (var pair in query.Split('&'))
            {
                if (pair.StartsWith("name=", StringComparison.OrdinalIgnoreCase))
                    name = Uri.UnescapeDataString(pair.Substring(5));
            }
            if (string.IsNullOrWhiteSpace(name) && headers.TryGetValue("X-Filename", out var xf)) name = xf;
            name = SanitizeName(name ?? "upload.bin");

            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            string target = EnsureUnique(Path.Combine(downloads, name));
            await File.WriteAllBytesAsync(target, body);
            AppLog.Write("LAN", "收到手机文件：" + target + " (" + body.Length + " bytes)");
            string resp = JsonSerializer.Serialize(new { ok = true, saved = Path.GetFileName(target) });
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(resp));
            return;
        }

        await WriteResponse(ns, 404, "Not Found", "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("404"));
    }

    private static async Task WriteResponse(NetworkStream ns, int code, string reason, string contentType, byte[] body, Dictionary<string, string> extra = null)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        if (extra != null)
            foreach (var kv in extra) sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        sb.Append("\r\n");
        byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
        await ns.WriteAsync(head);
        if (body.Length > 0) await ns.WriteAsync(body);
        await ns.FlushAsync();
    }
}

public sealed partial class MainWindow
{
    private string BuildConfigBundleJson()
    {
        var bundle = new { preferences, bookmarks, searchHistory = searchQueries };
        return JsonSerializer.Serialize(bundle);
    }

    private MenuFlyoutSubItem BuildSyncMenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "同步与快传", Icon = MenuIcon("\uE896") };
        var settings = new MenuFlyoutItem { Text = "WebDAV 同步设置…" };
        settings.Click += (_, _) => _ = ShowWebDavSettingsAsync();
        var up = new MenuFlyoutItem { Text = "上传配置到 WebDAV" };
        up.Click += (_, _) => _ = UploadConfigAsync();
        var down = new MenuFlyoutItem { Text = "从 WebDAV 下载并导入" };
        down.Click += (_, _) => _ = DownloadConfigAsync();
        var lan = new MenuFlyoutItem { Text = "局域网快传 / 扫码…" };
        lan.Click += (_, _) => _ = ShowLanTransferAsync();
        sub.Items.Add(settings);
        sub.Items.Add(up);
        sub.Items.Add(down);
        sub.Items.Add(new MenuFlyoutSeparator());
        sub.Items.Add(lan);
        return sub;
    }

    private async Task ShowWebDavSettingsAsync()
    {
        var cfg = SyncStore.Load();
        var urlBox = new TextBox { Text = cfg.WebDavUrl, PlaceholderText = "https://dav.jianguoyun.com/dav/" };
        var userBox = new TextBox { Text = cfg.User, PlaceholderText = "坚果云账号" };
        var passBox = new PasswordBox { Password = cfg.Password, PlaceholderText = "应用密码（非登录密码）" };
        var pathBox = new TextBox { Text = cfg.RemotePath, PlaceholderText = "ChaoguangBrowser/config.json" };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "WebDAV 可把配置（偏好设置、书签、搜索历史）同步到坚果云等支持 WebDAV 的网盘，无需注册本浏览器账号。坚果云请在“账户信息 → 安全选项 → 第三方应用管理”添加应用密码；服务器地址 https://dav.jianguoyun.com/dav/ 。密码仅保存在本机 sync.json。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock { Text = "服务器地址", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(urlBox);
        panel.Children.Add(new TextBlock { Text = "账号", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(userBox);
        panel.Children.Add(new TextBlock { Text = "应用密码", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(passBox);
        panel.Children.Add(new TextBlock { Text = "远程文件路径", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(pathBox);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "WebDAV 同步设置",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            cfg.WebDavUrl = string.IsNullOrWhiteSpace(urlBox.Text) ? "https://dav.jianguoyun.com/dav/" : urlBox.Text.Trim();
            cfg.User = userBox.Text?.Trim() ?? "";
            cfg.Password = passBox.Password ?? "";
            cfg.RemotePath = string.IsNullOrWhiteSpace(pathBox.Text) ? "ChaoguangBrowser/config.json" : pathBox.Text.Trim();
            SyncStore.Save(cfg);
            Status.Text = "WebDAV 设置已保存。";
        }
    }

    private async Task UploadConfigAsync()
    {
        var cfg = SyncStore.Load();
        if (string.IsNullOrWhiteSpace(cfg.WebDavUrl) || string.IsNullOrWhiteSpace(cfg.User) || string.IsNullOrWhiteSpace(cfg.Password))
        {
            await ShowMessageAsync("WebDAV 同步", "请先在“同步与快传 → WebDAV 同步设置”填写服务器、账号与应用密码。");
            return;
        }
        try
        {
            string json = BuildConfigBundleJson();
            await WebDavClient.UploadAsync(cfg, json);
            AppLog.Write("SYNC", "上传配置到 " + cfg.RemotePath);
            await ShowMessageAsync("WebDAV 同步", "配置已上传：" + cfg.RemotePath);
        }
        catch (Exception ex)
        {
            AppLog.Write("SYNC", "上传失败：" + ex.Message);
            await ShowMessageAsync("上传失败", ex.Message);
        }
    }

    private async Task DownloadConfigAsync()
    {
        var cfg = SyncStore.Load();
        if (string.IsNullOrWhiteSpace(cfg.WebDavUrl) || string.IsNullOrWhiteSpace(cfg.User))
        {
            await ShowMessageAsync("WebDAV 同步", "请先在“同步与快传 → WebDAV 同步设置”填写账号。");
            return;
        }
        try
        {
            string json = await WebDavClient.DownloadAsync(cfg);
            await ApplyConfigBundleJsonAsync(json);
            AppLog.Write("SYNC", "从 WebDAV 下载并导入配置");
            await ShowMessageAsync("WebDAV 同步", "已从 WebDAV 下载并导入配置。部分启动参数建议重启后完全生效。");
        }
        catch (Exception ex)
        {
            AppLog.Write("SYNC", "下载/导入失败：" + ex.Message);
            await ShowMessageAsync("下载或导入失败", ex.Message);
        }
    }

    private async Task ShowLanTransferAsync()
    {
        LanTransfer.Start(8765);
        string url = "http://" + LanTransfer.LanIp + ":" + LanTransfer.Port + "/";

        var qrImg = new Image { Width = 220, Height = 220, HorizontalAlignment = HorizontalAlignment.Center };
        try
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
            using var qr = new PngByteQRCode(data);
            byte[] png = qr.GetGraphic(8);
            var bmp = new BitmapImage();
            using (var ms = new MemoryStream(png))
                await bmp.SetSourceAsync(ms.AsRandomAccessStream());
            qrImg.Source = bmp;
        }
        catch (Exception ex) { AppLog.Write("LAN", "QR 生成失败：" + ex.Message); }

        var urlText = new TextBlock { Text = url, TextAlignment = TextAlignment.Center, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        var listPanel = new StackPanel { Spacing = 4 };
        void RefreshShares()
        {
            listPanel.Children.Clear();
            if (LanTransfer.Shares.Count == 0)
                listPanel.Children.Add(new TextBlock { Text = "（暂无分享文件）", Opacity = 0.6 });
            else
                foreach (var f in LanTransfer.Shares)
                    listPanel.Children.Add(new TextBlock { Text = "• " + f.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        }
        RefreshShares();

        var pickBtn = new Button { Content = "选择要分享的文件" };
        pickBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var files = await picker.PickMultipleFilesAsync();
                if (files != null)
                {
                    foreach (var f in files)
                    {
                        if (!LanTransfer.Shares.Any(x => string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase)))
                        {
                            long size = 0;
                            try { size = new FileInfo(f.Path).Length; } catch { }
                            LanTransfer.Shares.Add(new LanSharedFile { Name = f.Name, Path = f.Path, Size = size });
                        }
                    }
                    RefreshShares();
                }
            }
            catch (Exception ex) { AppLog.Write("LAN", "选择分享文件失败：" + ex.Message); }
        };

        var stopBtn = new Button { Content = "停止快传并关闭" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "手机与电脑连接同一 Wi-Fi，用手机浏览器扫码或打开网址：可下载电脑分享的文件，也可把手机文件上传到电脑“下载”文件夹。首次运行若 Windows 防火墙提示，请允许专用网络访问。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(qrImg);
        panel.Children.Add(urlText);
        panel.Children.Add(pickBtn);
        panel.Children.Add(listPanel);
        panel.Children.Add(stopBtn);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "局域网快传（无需账号）",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            CloseButtonText = "关闭"
        };
        stopBtn.Click += (_, _) => dlg.Hide();
        await dlg.ShowAsync();
        LanTransfer.Stop();
    }
}
