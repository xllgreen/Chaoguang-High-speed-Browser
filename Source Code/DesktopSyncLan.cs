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

namespace Chaoguang.Desktop;

// ===================== WebDAV 同步配置 =====================
internal sealed class SyncConfig
{
    public string WebDavUrl { get; set; } = "https://dav.jianguoyun.com/dav/";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string RemotePath { get; set; } = "ChaoguangBrowser/config.json";
    /// <summary>可选的同步包端到端加密口令；为空表示远程包保持旧版明文。本地用 DPAPI 保护，不上传。</summary>
    public string PackagePassphrase { get; set; } = "";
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
                if (c != null) { c.Password = SecretProtector.Unprotect(c.Password); c.PackagePassphrase = SecretProtector.Unprotect(c.PackagePassphrase); return c; }
            }
        }
        catch { }
        return new SyncConfig();
    }

    public static void Save(SyncConfig c)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var toWrite = new SyncConfig { WebDavUrl = c.WebDavUrl, User = c.User, Password = SecretProtector.Protect(c.Password), RemotePath = c.RemotePath, PackagePassphrase = SecretProtector.Protect(c.PackagePassphrase) };
            File.WriteAllText(FilePath, JsonSerializer.Serialize(toWrite));
        }
        catch (Exception ex) { AppLog.Write("SYNC", "保存设置失败：" + ex.Message); }
    }
}

// ===================== 同步状态（记录上次见到的远程包时间戳，用于尽力而为的冲突检测） =====================
internal sealed class SyncState
{
    public string LastRemoteUpdatedAt { get; set; } = "";
    public string LastRemotePath { get; set; } = "";
}

internal static class SyncStateStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string FilePath => Path.Combine(Dir, "sync-state.json");

    public static SyncState Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<SyncState>(File.ReadAllText(FilePath)) ?? new SyncState(); }
        catch { }
        return new SyncState();
    }

    public static void Save(SyncState s)
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(s ?? new SyncState())); }
        catch (Exception ex) { AppLog.Write("SYNC", "保存同步状态失败：" + ex.Message); }
    }
}

// ===================== 同步版本历史（自动本地备份，DPAPI 加密，保留最近 30 份） =====================
internal static class SyncHistoryStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "sync-history");

    public static void Save(string content, string label)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            // 历史快照整体再做一次 DPAPI 加密，避免 bundle 内可能包含的接口密钥等在 history 目录明文落盘。
            string toWrite = SecretProtector.Protect(content ?? "");
            string safe = new string((label ?? "snapshot").Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch).ToArray());
            if (safe.Length > 40) safe = safe.Substring(0, 40);
            string file = Path.Combine(Dir, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "_" + safe + ".dat");
            File.WriteAllText(file, toWrite);
            Prune();
        }
        catch (Exception ex) { AppLog.Write("SYNC", "保存历史备份失败：" + ex.Message); }
    }

    public static List<(string File, DateTime Time, string Name)> List()
    {
        var result = new List<(string, DateTime, string)>();
        try
        {
            if (!Directory.Exists(Dir)) return result;
            foreach (var f in Directory.GetFiles(Dir, "*.dat"))
            {
                try { result.Add((f, File.GetLastWriteTime(f), Path.GetFileNameWithoutExtension(f))); } catch { }
            }
        }
        catch { }
        return result.OrderByDescending(x => x.Item2).Take(30).ToList();
    }

    /// <summary>读取并 DPAPI 解密一份历史；返回内容可能是明文 bundle，也可能是 cgpp1: 远程加密信封（需再用同步包口令解密）。</summary>
    public static string Read(string file)
    {
        try { return SecretProtector.Unprotect(File.ReadAllText(file)); }
        catch (Exception ex) { AppLog.Write("SYNC", "读取历史备份失败：" + ex.Message); return null; }
    }

    private static void Prune()
    {
        try
        {
            if (!Directory.Exists(Dir)) return;
            var old = Directory.GetFiles(Dir, "*.dat").OrderByDescending(f => File.GetLastWriteTime(f)).Skip(30);
            foreach (var f in old) { try { File.Delete(f); } catch { } }
        }
        catch { }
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

    // 附近协同：电脑推给手机的最新文字/链接，以及手机发到电脑的文字队列。仅在局域网内流转，不走公网、无需账号。
    public static string PcText { get; set; } = "";
    public static DateTime PcTextAt { get; set; } = DateTime.MinValue;
    public static string DeviceName => Environment.MachineName;
    public static readonly System.Collections.Concurrent.ConcurrentQueue<(string Text, DateTime At)> Incoming = new();

    public static void PushPcText(string text)
    {
        PcText = text ?? "";
        PcTextAt = DateTime.UtcNow;
    }

    public static void EnqueueIncoming(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        Incoming.Enqueue((text, DateTime.Now));
        // 防止异常情况下队列无限增长：超过 100 条丢弃最旧的。
        while (Incoming.Count > 100 && Incoming.TryDequeue(out _)) { }
    }

    // 主窗口注册的宿主桥：把剪贴板 / 当前标签 / 遥控指令切回 UI 线程执行。参数：(动作, 负载) => 结果字符串。
    public static Func<string, string, Task<string>> HostInvokeAsync;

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
        // 每次新开快传会话时清空上一次的共享文字与待收消息，避免旧内容被新接入的设备看到。
        PcText = "";
        PcTextAt = DateTime.MinValue;
        while (Incoming.TryDequeue(out _)) { }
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

    private const string PageTemplate = @"<!doctype html><html><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>晁光快传</title><style>
body{line-height:1.5;}
.card{border:1px solid #e3e0ee;border-radius:12px;padding:12px 14px;margin:14px 0;background:#faf9ff;}
.tag{font-size:12px;color:#5b2d9e;font-weight:600;margin-bottom:6px;}
.muted{color:#888;font-size:13px;}
textarea{width:100%;box-sizing:border-box;min-height:72px;padding:8px;border-radius:8px;border:1px solid #ccc;font-size:14px;margin-top:6px;}
button{margin-top:8px;padding:8px 14px;border-radius:8px;border:0;background:#5b2d9e;color:#fff;font-size:14px;cursor:pointer;}
pre{white-space:pre-wrap;word-break:break-word;background:#fff;border:1px solid #eee;border-radius:8px;padding:10px;font-size:14px;margin:8px 0;}
a{color:#5b2d9e;word-break:break-all;}
input[type=file]{font-size:14px;margin-top:6px;}
h3{margin:18px 0 6px;}
</style></head><body style='font-family:sans-serif;max-width:580px;margin:24px auto;padding:0 14px;color:#222;'>
<h2>晁光高速浏览器 · 附近快传</h2>
<p class='muted'>手机与电脑连接同一 Wi-Fi / 局域网即可使用，无需注册、不走公网。可互传文字、链接、剪贴板和文件；扫码或打开下方网址连接。</p>

<div class='card'>
  <div class='tag'>电脑推来的内容（每 2 秒自动刷新）</div>
  <div id='pc'><p class='muted'>暂无。在电脑端点“推送当前标签 / 推送文字”后会自动显示在这里。</p></div>
</div>

<div class='card'>
  <div class='tag'>发送文字 / 链接到电脑</div>
  <textarea id='msg' placeholder='输入或粘贴文字、链接，点发送；电脑端可一键复制或在浏览器打开。'></textarea>
  <button onclick='sendText()'>发送到电脑</button>
  <span id='txtst' class='muted'></span>
</div>

<script>
var lastAt='';
function setTxtSt(s){ var e=document.getElementById('txtst'); if(e) e.textContent=s; }
function copyPc(t){
  if(navigator.clipboard && navigator.clipboard.writeText){
    navigator.clipboard.writeText(t).then(function(){ setTxtSt('已复制到手机剪贴板。'); },function(){ setTxtSt('复制失败，请长按文字手动选择复制。'); });
  } else { setTxtSt('此浏览器不支持自动复制，请长按文字手动复制。'); }
}
function renderPc(d){
  var box=document.getElementById('pc');
  box.textContent='';
  var t=d.pcText||'';
  if(!t){
    var p=document.createElement('p'); p.className='muted';
    p.textContent='暂无。在电脑端点“推送当前标签 / 推送文字”后会自动显示在这里。';
    box.appendChild(p); return;
  }
  var trim=t.replace(/^\s+|\s+$/g,'');
  if(/^https?:\/\//i.test(trim)){
    var a=document.createElement('a');
    a.href=trim; a.target='_blank'; a.rel='noopener';
    a.textContent='在手机打开：'+trim;
    box.appendChild(a);
  }
  var pre=document.createElement('pre'); pre.textContent=t; box.appendChild(pre);
  var btn=document.createElement('button'); btn.textContent='复制到手机剪贴板';
  btn.onclick=function(){ copyPc(t); };
  box.appendChild(btn);
}
async function poll(){
  try{
    var r=await fetch('/state'); var d=await r.json();
    if((d.at||'')!==lastAt){ lastAt=d.at||''; renderPc(d); }
  }catch(e){}
}
setInterval(poll,2000); poll();
async function sendText(){
  var m=document.getElementById('msg'); var v=m.value;
  if(!v.replace(/^\s+|\s+$/g,'')){ setTxtSt('请先输入文字或链接。'); return; }
  setTxtSt('发送中…');
  try{
    await fetch('/text',{method:'POST',body:v});
    setTxtSt('已发送到电脑。'); m.value='';
  }catch(e){ setTxtSt('发送失败：'+e); }
}
</script>

<div class='card'>
  <div class='tag'>遥控器（控制电脑当前标签）</div>
  <div style='display:flex;flex-wrap:wrap;gap:8px;'>
    <button onclick='cgRemote(&quot;up&quot;)'>↑ 上滚</button>
    <button onclick='cgRemote(&quot;down&quot;)'>↓ 下滚</button>
    <button onclick='cgRemote(&quot;top&quot;)'>顶部</button>
    <button onclick='cgRemote(&quot;bottom&quot;)'>底部</button>
    <button onclick='cgRemote(&quot;back&quot;)'>后退</button>
    <button onclick='cgRemote(&quot;forward&quot;)'>前进</button>
    <button onclick='cgRemote(&quot;playpause&quot;)'>播放 / 暂停</button>
  </div>
  <div class='tag' style='margin-top:10px;'>输入文字到电脑当前聚焦的输入框</div>
  <textarea id='cgRText' placeholder='先在电脑网页点一个输入框，再在此输入并发送…'></textarea>
  <button onclick='cgRemoteType()'>输入到电脑页面</button>
  <span id='cgRst' class='muted'></span>
</div>

<div class='card'>
  <div class='tag'>剪贴板与扫码续看</div>
  <button onclick='cgPullClip()'>获取电脑剪贴板</button>
  <button onclick='cgPushClip()'>把上方“发送文字”框内容写入电脑剪贴板</button>
  <button onclick='cgContinue()'>在手机打开电脑当前标签</button>
  <div id='cgClip' class='muted' style='margin-top:8px;white-space:pre-wrap;word-break:break-word;'></div>
</div>

<script>
function cgRstat(s){ var e=document.getElementById('cgRst'); if(e) e.textContent=s; }
async function cgRemote(cmd){
  try{ await fetch('/remote',{method:'POST',body:JSON.stringify({cmd:cmd})}); cgRstat('已发送：'+cmd); }
  catch(e){ cgRstat('遥控失败：'+e); }
}
async function cgRemoteType(){
  var v=document.getElementById('cgRText').value;
  if(!v.replace(/^\s+|\s+$/g,'')){ cgRstat('请先输入要填入的文字。'); return; }
  try{ await fetch('/remote',{method:'POST',body:JSON.stringify({cmd:'type',text:v})}); cgRstat('已发送到电脑页面。'); }
  catch(e){ cgRstat('发送失败：'+e); }
}
async function cgPullClip(){
  var box=document.getElementById('cgClip');
  try{
    var r=await fetch('/clipboard'); var d=await r.json();
    var t=d.text||'';
    box.textContent = t ? ('电脑剪贴板：'+t) : '电脑剪贴板为空。';
  }catch(e){ box.textContent='获取失败：'+e; }
}
async function cgPushClip(){
  var v=document.getElementById('msg').value;
  if(!v.replace(/^\s+|\s+$/g,'')){ document.getElementById('cgClip').textContent='请先在“发送文字 / 链接到电脑”框里输入内容。'; return; }
  try{ await fetch('/clipboard',{method:'POST',body:v}); document.getElementById('cgClip').textContent='已写入电脑剪贴板，可在电脑直接粘贴。'; }
  catch(e){ document.getElementById('cgClip').textContent='写入失败：'+e; }
}
async function cgContinue(){
  try{
    var r=await fetch('/tab'); var d=await r.json();
    if(d && d.url){ window.open(d.url,'_blank','noopener'); }
    else { document.getElementById('cgClip').textContent='电脑当前没有可打开的网页。'; }
  }catch(e){ document.getElementById('cgClip').textContent='获取当前标签失败：'+e; }
}
</script>

<h3>电脑分享的文件</h3>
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

        if (method == "GET" && path == "/state")
        {
            var state = new
            {
                pcText = LanTransfer.PcText ?? "",
                at = LanTransfer.PcTextAt == DateTime.MinValue ? "" : LanTransfer.PcTextAt.ToString("o"),
                device = LanTransfer.DeviceName
            };
            byte[] sj = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(state));
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", sj);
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

        if (method == "POST" && path == "/text")
        {
            string text = Encoding.UTF8.GetString(body ?? Array.Empty<byte>());
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            LanTransfer.EnqueueIncoming(text);
            AppLog.Write("LAN", "收到手机文字：" + text.Length + " 字符");
            string tresp = JsonSerializer.Serialize(new { ok = true });
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(tresp));
            return;
        }

        // ===== 附近协同：电脑剪贴板读取 / 写入 =====
        if (method == "GET" && path == "/clipboard")
        {
            string text = "";
            var host = LanTransfer.HostInvokeAsync;
            if (host != null)
            {
                try { text = await host("clip.get", null) ?? ""; }
                catch (Exception ex) { AppLog.Write("LAN", "读取电脑剪贴板失败：" + ex.Message); }
            }
            byte[] cb = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true, text }));
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", cb);
            return;
        }

        if (method == "POST" && path == "/clipboard")
        {
            string text = Encoding.UTF8.GetString(body ?? Array.Empty<byte>());
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            var host = LanTransfer.HostInvokeAsync;
            if (host != null)
            {
                try { await host("clip.set", text); }
                catch (Exception ex) { AppLog.Write("LAN", "写入电脑剪贴板失败：" + ex.Message); }
            }
            byte[] cb = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true }));
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", cb);
            return;
        }

        // ===== 附近协同：手机主动获取电脑当前标签（扫码续看） =====
        if (method == "GET" && path == "/tab")
        {
            string json = "{\"url\":\"\",\"title\":\"\"}";
            var host = LanTransfer.HostInvokeAsync;
            if (host != null)
            {
                try { json = await host("tab.current", null) ?? json; }
                catch (Exception ex) { AppLog.Write("LAN", "读取当前标签失败：" + ex.Message); }
            }
            byte[] tb = Encoding.UTF8.GetBytes(json);
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", tb);
            return;
        }

        // ===== 附近协同：手机遥控器指令（滚动 / 导航 / 播放 / 输入） =====
        if (method == "POST" && path == "/remote")
        {
            string payload = Encoding.UTF8.GetString(body ?? Array.Empty<byte>());
            if (payload.Length > 0 && payload[0] == '\uFEFF') payload = payload.Substring(1);
            var host = LanTransfer.HostInvokeAsync;
            if (host != null)
            {
                try { await host("remote", payload); }
                catch (Exception ex) { AppLog.Write("LAN", "遥控指令失败：" + ex.Message); }
            }
            byte[] rb = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { ok = true }));
            await WriteResponse(ns, 200, "OK", "application/json; charset=utf-8", rb);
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
        var bundle = new
        {
            updatedAt = DateTime.UtcNow.ToString("o"),
            device = Environment.MachineName,
            preferences,
            bookmarks,
            searchHistory = searchQueries
        };
        return JsonSerializer.Serialize(bundle);
    }

    /// <summary>尽力读取明文 bundle 的 updatedAt；传入加密信封或无法解析时返回 null（不抛异常）。</summary>
    private static DateTimeOffset? TryParseUpdatedAt(string plainJson)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(plainJson)) return null;
            if (plainJson.TrimStart().StartsWith("cgpp1:", StringComparison.Ordinal)) return null;
            using var doc = JsonDocument.Parse(plainJson);
            if (doc.RootElement.TryGetProperty("updatedAt", out var el) &&
                el.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(el.GetString(), out var dto)) return dto;
        }
        catch { }
        return null;
    }

    /// <summary>简单的确认对话框（返回是否点了主按钮）。</summary>
    private async Task<bool> ConfirmAsync(string title, string content, string primary, string close)
    {
        try
        {
            var dlg = new ContentDialog
            {
                XamlRoot = PageArea.XamlRoot,
                Title = title,
                Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = primary,
                CloseButtonText = close,
                DefaultButton = ContentDialogButton.Close
            };
            return await dlg.ShowAsync() == ContentDialogResult.Primary;
        }
        catch { return false; }
    }

    /// <summary>提示输入同步包口令；返回 (口令, 是否在本机记住)，取消返回 null。</summary>
    private async Task<(string Pass, bool Remember)?> PromptPackagePassphraseAsync(string title)
    {
        var box = new PasswordBox { PlaceholderText = "同步包加密口令" };
        var remember = new CheckBox { Content = "在本机记住口令（用 Windows DPAPI 加密保存，不上传）", IsChecked = true };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        panel.Children.Add(remember);
        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "同步包口令",
            Content = panel,
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        return (box.Password ?? "", remember.IsChecked == true);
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
        var hist = new MenuFlyoutItem { Text = "同步历史与备份…" };
        hist.Click += (_, _) => _ = ShowSyncHistoryAsync();
        var lan = new MenuFlyoutItem { Text = "局域网快传 / 扫码…" };
        lan.Click += (_, _) => _ = ShowLanTransferAsync();
        sub.Items.Add(settings);
        sub.Items.Add(up);
        sub.Items.Add(down);
        sub.Items.Add(hist);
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
        var pkgPassBox = new PasswordBox { Password = cfg.PackagePassphrase, PlaceholderText = "可选：同步包端到端加密口令" };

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

        panel.Children.Add(new TextBlock { Text = "同步包加密口令（可选，端到端）", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(pkgPassBox);
        panel.Children.Add(new TextBlock
        {
            Text = "填写后，上传到 WebDAV 的整个配置包（偏好、书签、搜索历史及其中可能保存的接口密钥）会用 PBKDF2 + AES-GCM 加密（cgpp1: 信封），WebDAV 服务器只看到密文；新设备下载时需输入相同口令。口令本身用 DPAPI 保存在本机 sync.json，不会上传。留空则保持旧版明文包（不推荐）。忘记口令将无法解密远程包。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12
        });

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
            cfg.PackagePassphrase = pkgPassBox.Password ?? "";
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

        string json = BuildConfigBundleJson();
        var localTime = TryParseUpdatedAt(json);
        string localUpdatedAt = localTime?.ToString("o") ?? DateTime.UtcNow.ToString("o");

        // 上传前：备份远程现有版本，并做尽力而为的冲突检测（远程在你上次同步后被其他设备更新过则弹出三选一）。
        try
        {
            string remoteRaw = await WebDavClient.DownloadAsync(cfg);
            if (!string.IsNullOrWhiteSpace(remoteRaw))
            {
                SyncHistoryStore.Save(remoteRaw, "remote-before-upload");

                string remotePlain = remoteRaw;
                if (remoteRaw.TrimStart().StartsWith("cgpp1:", StringComparison.Ordinal))
                    remotePlain = SecretProtector.UnprotectWithPassphrase(remoteRaw, cfg.PackagePassphrase ?? "");

                var remoteTime = TryParseUpdatedAt(remotePlain);
                var state = SyncStateStore.Load();
                DateTimeOffset? lastTime = null;
                if (!string.IsNullOrWhiteSpace(state.LastRemoteUpdatedAt) &&
                    DateTimeOffset.TryParse(state.LastRemoteUpdatedAt, out var lt)) lastTime = lt;

                if (remoteTime.HasValue && lastTime.HasValue && remoteTime.Value > lastTime.Value)
                {
                    string choice = await ShowSyncConflictDialogAsync(json, localTime, remotePlain, remoteTime.Value);
                    if (choice == "cancel") { Status.Text = "已取消：未上传也未下载。"; return; }
                    if (choice == "remote")
                    {
                        // 保留远程并下载：先备份本机，再导入已下载并解密的远程包，更新同步状态。
                        // 无论导入成功与否，选择“保留远程”后都直接结束，绝不再走到上传覆盖远程。
                        try
                        {
                            try { SyncHistoryStore.Save(BuildConfigBundleJson(), "local-before-keep-remote"); } catch { }
                            await ApplyConfigBundleJsonAsync(remotePlain);
                            var keptState = SyncStateStore.Load();
                            keptState.LastRemoteUpdatedAt = remoteTime.Value.ToString("o");
                            keptState.LastRemotePath = cfg.RemotePath;
                            SyncStateStore.Save(keptState);
                            AppLog.Write("SYNC", "冲突解决：保留远程版本并导入，未上传覆盖。");
                            await ShowMessageAsync("WebDAV 同步", "已保留并导入远程版本；本机原配置已自动加密备份到“同步历史与备份”，可随时恢复。");
                        }
                        catch (Exception rex)
                        {
                            AppLog.Write("SYNC", "保留远程并导入失败：" + rex.Message);
                            await ShowMessageAsync("保留远程版本失败", "导入远程配置时出错，已取消本次上传、未覆盖远程：\n" + rex.Message);
                        }
                        return;
                    }
                    // choice == "local"：保留本机并上传覆盖；旧远程版本已在上方加密备份到同步历史。
                    AppLog.Write("SYNC", "冲突解决：保留本机版本并上传覆盖远程。");
                }
            }
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("不存在"))
        {
            // 远程还没有配置文件，属于首次上传，无需备份或冲突处理。
        }
        catch (Exception ex)
        {
            AppLog.Write("SYNC", "上传前备份/检查失败（继续尝试上传）：" + ex.Message);
        }

        try
        {
            bool encrypted = !string.IsNullOrWhiteSpace(cfg.PackagePassphrase);
            string payload = encrypted ? SecretProtector.ProtectWithPassphrase(json, cfg.PackagePassphrase) : json;

            await WebDavClient.UploadAsync(cfg, payload);

            var st = SyncStateStore.Load();
            st.LastRemoteUpdatedAt = localUpdatedAt;
            st.LastRemotePath = cfg.RemotePath;
            SyncStateStore.Save(st);

            AppLog.Write("SYNC", "上传配置到 " + cfg.RemotePath + (encrypted ? "（端到端加密）" : "（明文）"));
            await ShowMessageAsync("WebDAV 同步",
                (encrypted ? "配置已加密上传：" : "配置已上传：") + cfg.RemotePath +
                (encrypted ? "\n远程包已用口令加密，WebDAV 服务器仅保存密文。" : "\n提示：未设置同步包口令，远程为明文；可在同步设置中加口令做端到端加密。"));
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
            string raw = await WebDavClient.DownloadAsync(cfg);
            if (string.IsNullOrWhiteSpace(raw)) { await ShowMessageAsync("WebDAV 同步", "远程配置为空。"); return; }

            string json = raw;
            bool wasEncrypted = raw.TrimStart().StartsWith("cgpp1:", StringComparison.Ordinal);
            if (wasEncrypted)
            {
                string pass = cfg.PackagePassphrase ?? "";
                string decrypted = SecretProtector.UnprotectWithPassphrase(raw, pass);
                if (decrypted == null)
                {
                    var pr = await PromptPackagePassphraseAsync(string.IsNullOrWhiteSpace(pass)
                        ? "该同步包已用口令加密，请输入同步包口令。"
                        : "已保存的同步包口令无法解密（可能已更改），请重新输入。");
                    if (pr == null) { Status.Text = "已取消下载。"; return; }
                    pass = pr.Value.Pass;
                    decrypted = SecretProtector.UnprotectWithPassphrase(raw, pass);
                    if (decrypted == null) { await ShowMessageAsync("解密失败", "口令错误或同步包已损坏，未导入任何内容。"); return; }
                    if (pr.Value.Remember) { cfg.PackagePassphrase = pass; SyncStore.Save(cfg); }
                }
                json = decrypted;
            }

            // 导入前自动备份本机当前配置（DPAPI 加密历史），使下载/覆盖可回滚。
            try { SyncHistoryStore.Save(BuildConfigBundleJson(), "local-before-download"); } catch { }

            await ApplyConfigBundleJsonAsync(json);

            var remoteTime = TryParseUpdatedAt(json);
            if (remoteTime.HasValue)
            {
                var st = SyncStateStore.Load();
                st.LastRemoteUpdatedAt = remoteTime.Value.ToString("o");
                st.LastRemotePath = cfg.RemotePath;
                SyncStateStore.Save(st);
            }

            AppLog.Write("SYNC", "从 WebDAV 下载并导入配置" + (wasEncrypted ? "（加密包已解密）" : ""));
            await ShowMessageAsync("WebDAV 同步", "已下载并导入配置" + (wasEncrypted ? "（加密包已用口令解密）" : "") + "。导入前的本机配置已自动备份到“同步历史与备份”。部分启动参数建议重启后完全生效。");
        }
        catch (Exception ex)
        {
            AppLog.Write("SYNC", "下载/导入失败：" + ex.Message);
            await ShowMessageAsync("下载或导入失败", ex.Message);
        }
    }

    // ===================== 同步冲突解决 UI（差异概览 + 三选一保留） =====================
    // 返回 "local"（保留本机并上传）/ "remote"（保留远程并下载）/ "cancel"（取消）。
    private async Task<string> ShowSyncConflictDialogAsync(string localJson, DateTimeOffset? localTime, string remotePlain, DateTimeOffset remoteTime)
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "远程配置在你上次同步后被其他设备更新过。请选择保留哪一份：\n• 保留本地并上传：用本机版本覆盖远程；\n• 保留远程并下载：用远程版本覆盖本机（本机先自动备份）；\n• 取消：什么都不做。\n旧远程版本与本机当前配置都会先加密备份，可在“同步历史与备份”恢复。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.85,
            FontSize = 12
        });

        panel.Children.Add(MakeConflictCard("本机版本 · 保留并上传", FormatSyncTime(localTime), Encoding.UTF8.GetByteCount(localJson ?? ""), SummarizeBundle(localJson)));
        panel.Children.Add(MakeConflictCard("远程版本 · 保留并下载", FormatSyncTime(remoteTime), Encoding.UTF8.GetByteCount(remotePlain ?? ""), SummarizeBundle(remotePlain)));

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "同步冲突：选择要保留的版本",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520, Width = 520 },
            PrimaryButtonText = "保留本地并上传",
            SecondaryButtonText = "保留远程并下载",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };
        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary) return "local";
        if (result == ContentDialogResult.Secondary) return "remote";
        return "cancel";
    }

    private static StackPanel MakeConflictCard(string title, string time, long bytes, string summary)
    {
        var card = new StackPanel { Spacing = 3, Margin = new Thickness(0, 6, 0, 6) };
        card.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        card.Children.Add(new TextBlock { Text = "时间：" + time + "    大小：" + (bytes / 1024.0).ToString("0.0") + " KB", Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        card.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.92 });
        return card;
    }

    private static string FormatSyncTime(DateTimeOffset? t) => t.HasValue ? t.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "未知";

    // 以不依赖具体 schema 的方式概览配置包：遍历顶层字段，数组给项数、对象给设置项数；
    // 跳过时间/版本/口令等元字段；只输出计数，绝不输出具体值，避免把接口密钥等显示到界面。
    private static string SummarizeBundle(string json)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json)) return "（空配置包）";
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "配置数据";
            var lines = new List<string>();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                string lower = prop.Name.ToLowerInvariant();
                if (lower == "updatedat" || lower == "updated_at" || lower == "version" || lower == "appversion"
                    || lower == "kind" || lower == "type" || lower == "passphrase" || lower == "packagepassphrase")
                    continue;

                string val;
                switch (prop.Value.ValueKind)
                {
                    case JsonValueKind.Array:
                        val = prop.Value.GetArrayLength() + " 项";
                        break;
                    case JsonValueKind.Object:
                        int n = 0;
                        foreach (var _ in prop.Value.EnumerateObject()) n++;
                        val = n + " 项设置";
                        break;
                    case JsonValueKind.String:
                    case JsonValueKind.Number:
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        val = "已包含";
                        break;
                    default:
                        continue;
                }
                lines.Add(TranslateBundleSection(prop.Name) + "：" + val);
            }
            return lines.Count == 0 ? "配置数据" : string.Join("\n", lines);
        }
        catch { return "配置包（无法解析明细）"; }
    }

    private static string TranslateBundleSection(string name)
    {
        switch ((name ?? "").ToLowerInvariant())
        {
            case "preferences":
            case "settings":
            case "prefs": return "偏好设置";
            case "bookmarks":
            case "favorites": return "收藏夹";
            case "history":
            case "searchhistory": return "历史记录";
            case "passwords": return "密码";
            case "searchengines": return "搜索引擎";
            case "userscripts": return "用户脚本";
            case "containers": return "容器";
            default: return name;
        }
    }

    // ===================== 同步历史与备份（查看 / 恢复） =====================
    private async Task ShowSyncHistoryAsync()
    {
        var panel = new StackPanel { Spacing = 8, Width = 560 };
        panel.Children.Add(new TextBlock
        {
            Text = "每次上传覆盖远程前、以及下载导入前，都会自动把相关配置加密备份到本机（DPAPI），保留最近 30 份。恢复“远程旧版本”等加密备份时需要同步包口令。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12
        });

        var list = new ListView { MaxHeight = 380, SelectionMode = ListViewSelectionMode.Single };
        void Render()
        {
            list.Items.Clear();
            var rows = SyncHistoryStore.List();
            if (rows.Count == 0)
            {
                list.Items.Add(new ListViewItem { Content = new TextBlock { Text = "还没有历史备份。", Opacity = 0.6 }, IsEnabled = false });
                return;
            }
            foreach (var r in rows)
            {
                string label = r.Name;
                string kind = label.Contains("remote") ? "远程旧版本"
                    : label.Contains("before-download") ? "下载前本机"
                    : label.Contains("before-restore") ? "恢复前本机" : "备份";
                list.Items.Add(new ListViewItem
                {
                    Content = new TextBlock { Text = r.Time.ToString("yyyy-MM-dd HH:mm:ss") + "  ·  " + kind, TextWrapping = TextWrapping.Wrap },
                    Tag = r.File
                });
            }
        }
        Render();
        panel.Children.Add(list);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var restore = new Button { Content = "恢复选中版本" };
        var refresh = new Button { Content = "刷新" };
        btnRow.Children.Add(restore);
        btnRow.Children.Add(refresh);
        panel.Children.Add(btnRow);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "同步历史与备份",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520, Width = 600 },
            CloseButtonText = "关闭"
        };
        refresh.Click += (_, _) => Render();
        restore.Click += async (_, _) =>
        {
            var file = (list.SelectedItem as ListViewItem)?.Tag as string;
            if (string.IsNullOrEmpty(file)) { await ShowMessageAsync("同步历史", "请先选择一个备份版本。"); return; }

            string text = SyncHistoryStore.Read(file);
            if (string.IsNullOrEmpty(text)) { await ShowMessageAsync("恢复失败", "无法读取或解密该备份（本机 DPAPI）。"); return; }

            string json = text;
            if (text.TrimStart().StartsWith("cgpp1:", StringComparison.Ordinal))
            {
                var cfg = SyncStore.Load();
                string pass = cfg.PackagePassphrase ?? "";
                string dec = SecretProtector.UnprotectWithPassphrase(text, pass);
                if (dec == null)
                {
                    var pr = await PromptPackagePassphraseAsync("该备份是加密的远程包，请输入同步包口令。");
                    if (pr == null) return;
                    pass = pr.Value.Pass;
                    dec = SecretProtector.UnprotectWithPassphrase(text, pass);
                    if (dec == null) { await ShowMessageAsync("解密失败", "口令错误或备份已损坏。"); return; }
                    if (pr.Value.Remember) { cfg.PackagePassphrase = pass; SyncStore.Save(cfg); }
                }
                json = dec;
            }

            bool go = await ConfirmAsync("恢复此备份？", "将用该版本覆盖当前配置（偏好、书签、搜索历史）。当前配置会先自动备份一份。", "恢复", "取消");
            if (!go) return;

            try { SyncHistoryStore.Save(BuildConfigBundleJson(), "local-before-restore"); } catch { }
            await ApplyConfigBundleJsonAsync(json);
            Render();
            await ShowMessageAsync("同步历史", "已恢复选中版本并导入。建议重启浏览器使部分设置完全生效。");
        };

        await dlg.ShowAsync();
    }

    private async Task ShowLanTransferAsync()
    {
        LanTransfer.Start(8765);
        LanTransfer.HostInvokeAsync = LanHostInvokeAsync;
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
        // ===== 附近协同：把当前标签 / 选中文字 / 手动内容推送到手机 =====
        var pushUrlBtn = new Button { Content = "推送当前标签网址到手机" };
        var pushSelBtn = new Button { Content = "推送页面选中文字到手机" };
        var manualBox = new TextBox { PlaceholderText = "或输入 / 粘贴要推送到手机的文字、链接…" };
        var pushManualBtn = new Button { Content = "推送输入内容" };
        var pushStatus = new TextBlock { Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap };

        pushUrlBtn.Click += (_, _) =>
        {
            string u = Browser?.CoreWebView2?.Source ?? "";
            if (string.IsNullOrWhiteSpace(u)) { pushStatus.Text = "当前没有可推送的标签网址。"; return; }
            LanTransfer.PushPcText(u);
            pushStatus.Text = "已推送当前网址，手机页面会自动显示，并可一键在手机打开。";
        };

        pushSelBtn.Click += async (_, _) =>
        {
            var core = Browser?.CoreWebView2;
            if (core == null) { pushStatus.Text = "没有活动网页。"; return; }
            try
            {
                string result = await core.ExecuteScriptAsync("window.getSelection ? window.getSelection().toString() : ''");
                string sel = "";
                try { sel = JsonSerializer.Deserialize<string>(result) ?? ""; } catch { }
                if (string.IsNullOrWhiteSpace(sel)) { pushStatus.Text = "当前页面没有选中的文字。"; return; }
                LanTransfer.PushPcText(sel);
                pushStatus.Text = "已推送选中文字（" + sel.Length + " 字符）到手机。";
            }
            catch (Exception ex) { pushStatus.Text = "读取选中文字失败：" + ex.Message; }
        };

        pushManualBtn.Click += (_, _) =>
        {
            string t = manualBox.Text ?? "";
            if (string.IsNullOrWhiteSpace(t)) { pushStatus.Text = "请先输入要推送的内容。"; return; }
            LanTransfer.PushPcText(t);
            manualBox.Text = "";
            pushStatus.Text = "已推送到手机。";
        };

        var pushPanel = new StackPanel { Spacing = 6 };
        pushPanel.Children.Add(new TextBlock { Text = "发送到手机（同一 Wi‑Fi / 局域网）", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        pushPanel.Children.Add(pushUrlBtn);
        pushPanel.Children.Add(pushSelBtn);
        pushPanel.Children.Add(manualBox);
        pushPanel.Children.Add(pushManualBtn);
        pushPanel.Children.Add(pushStatus);

        // ===== 手机发来的文字 / 链接 =====
        var incomingList = new StackPanel { Spacing = 4 };
        var incomingEmpty = new TextBlock { Text = "（暂无；在手机页面“发送文字 / 链接到电脑”后会出现在这里）", Opacity = 0.6, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var incomingPanel = new StackPanel { Spacing = 6 };
        incomingPanel.Children.Add(new TextBlock { Text = "手机发来的内容", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        incomingPanel.Children.Add(incomingList);
        incomingPanel.Children.Add(incomingEmpty);

        void AddIncomingRow((string Text, DateTime At) msg)
        {
            incomingEmpty.Visibility = Visibility.Collapsed;
            var tb = new TextBlock { Text = msg.Text ?? "", TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
            var copyBtn = new Button { Content = "复制到电脑剪贴板" };
            copyBtn.Click += (_, _) =>
            {
                try
                {
                    var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    data.SetText(msg.Text ?? "");
                    Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                    Status.Text = "已复制手机发来的内容到电脑剪贴板。";
                }
                catch (Exception ex) { AppLog.Write("LAN", "复制到剪贴板失败：" + ex.Message); }
            };
            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            btns.Children.Add(copyBtn);

            string trimmed = (msg.Text ?? "").Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                var openBtn = new Button { Content = "在电脑打开" };
                openBtn.Click += (_, _) =>
                {
                    try { CreateTab(trimmed); }
                    catch (Exception ex) { AppLog.Write("LAN", "打开链接失败：" + ex.Message); }
                };
                btns.Children.Add(openBtn);
            }

            var time = new TextBlock { Text = msg.At.ToString("HH:mm:ss"), Opacity = 0.5, FontSize = 11 };
            var sp = new StackPanel { Spacing = 3, Margin = new Thickness(0, 5, 0, 5) };
            sp.Children.Add(time);
            sp.Children.Add(tb);
            sp.Children.Add(btns);
            incomingList.Children.Add(sp);
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        timer.Tick += (_, _) =>
        {
            while (LanTransfer.Incoming.TryDequeue(out var msg))
            {
                try { AddIncomingRow(msg); }
                catch (Exception ex) { AppLog.Write("LAN", "显示手机消息失败：" + ex.Message); }
            }
        };
        timer.Start();

        panel.Children.Add(qrImg);
        panel.Children.Add(urlText);
        panel.Children.Add(pushPanel);
        panel.Children.Add(incomingPanel);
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
        timer.Stop();
        LanTransfer.Stop();
        LanTransfer.HostInvokeAsync = null;
    }

    // 局域网服务器在后台线程收到请求，这里统一切回 UI 线程访问剪贴板 / 活动 WebView2。
    private async Task<string> LanHostInvokeAsync(string action, string arg)
    {
        var tcs = new TaskCompletionSource<string>();
        bool queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                switch (action ?? "")
                {
                    case "clip.get":
                    {
                        string text = "";
                        try
                        {
                            var cv = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                            if (cv != null && cv.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                                text = await cv.GetTextAsync();
                        }
                        catch (Exception ex) { AppLog.Write("LAN", "读取剪贴板失败：" + ex.Message); }
                        tcs.TrySetResult(text ?? "");
                        break;
                    }
                    case "clip.set":
                    {
                        try
                        {
                            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                            dp.SetText(arg ?? "");
                            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                        }
                        catch (Exception ex) { AppLog.Write("LAN", "写入剪贴板失败：" + ex.Message); }
                        tcs.TrySetResult("ok");
                        break;
                    }
                    case "tab.current":
                    {
                        string url = Browser?.CoreWebView2?.Source ?? "";
                        string title = Browser?.CoreWebView2?.DocumentTitle ?? "";
                        tcs.TrySetResult(JsonSerializer.Serialize(new { url, title }));
                        break;
                    }
                    case "remote":
                    {
                        await ExecuteRemoteCommandAsync(arg ?? "");
                        tcs.TrySetResult("ok");
                        break;
                    }
                    default:
                        tcs.TrySetResult("");
                        break;
                }
            }
            catch (Exception ex)
            {
                AppLog.Write("LAN", "宿主桥执行失败：" + ex.Message);
                tcs.TrySetResult("");
            }
        });
        if (!queued) tcs.TrySetResult("");
        return await tcs.Task;
    }

    // 手机遥控器：把指令翻译成活动标签内的脚本。仅做滚动 / 导航 / 媒体播放 / 文本填入，不执行任意代码。
    private async Task ExecuteRemoteCommandAsync(string payload)
    {
        var core = Browser?.CoreWebView2;
        if (core == null) return;

        string cmd = "";
        string text = "";
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
            if (doc.RootElement.TryGetProperty("cmd", out var c)) cmd = c.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("text", out var t)) text = t.GetString() ?? "";
        }
        catch
        {
            cmd = (payload ?? "").Trim().ToLowerInvariant(); // 也允许直接发送纯文本指令
        }

        string script;
        switch ((cmd ?? "").Trim().ToLowerInvariant())
        {
            case "up": script = "window.scrollBy({top:-Math.round(window.innerHeight*0.8),behavior:'smooth'});"; break;
            case "down": script = "window.scrollBy({top:Math.round(window.innerHeight*0.8),behavior:'smooth'});"; break;
            case "top": script = "window.scrollTo({top:0,behavior:'smooth'});"; break;
            case "bottom": script = "window.scrollTo({top:(document.body?document.body.scrollHeight:document.documentElement.scrollHeight),behavior:'smooth'});"; break;
            case "back": script = "history.back();"; break;
            case "forward": script = "history.forward();"; break;
            case "playpause": script = "(function(){var v=document.querySelector('video,audio');if(v){if(v.paused){var p=v.play();if(p&&p.catch)p.catch(function(){});}else{v.pause();}}})();"; break;
            case "type":
            {
                // 用原生 value setter 以兼容 React/Vue 受控组件，并派发 input/change；contenteditable 单独处理。
                string safe = JsonSerializer.Serialize(text ?? "");
                script = "(function(t){var el=document.activeElement;if(!el)return;var tag=el.tagName;if(tag==='INPUT'||tag==='TEXTAREA'){var proto=(tag==='TEXTAREA')?window.HTMLTextAreaElement.prototype:window.HTMLInputElement.prototype;var d=Object.getOwnPropertyDescriptor(proto,'value');if(d&&d.set){d.set.call(el,t);}else{el.value=t;}el.dispatchEvent(new Event('input',{bubbles:true}));el.dispatchEvent(new Event('change',{bubbles:true}));}else if(el.isContentEditable){el.focus();el.textContent=t;el.dispatchEvent(new InputEvent('input',{bubbles:true,data:t}));}})(" + safe + ");";
                break;
            }
            default: return;
        }

        try { await core.ExecuteScriptAsync(script); }
        catch (Exception ex) { AppLog.Write("LAN", "遥控脚本执行失败：" + ex.Message); }
    }
}
