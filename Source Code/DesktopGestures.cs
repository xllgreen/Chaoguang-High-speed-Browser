using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Chaoguang.Desktop.Cef;
using System.Text.Json;

namespace Chaoguang.Desktop;

internal static class GesturePrefs
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string FilePath => Path.Combine(Dir, "gestures.json");

    public static bool Enabled { get; set; } = Load();

    private static bool Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                using var d = JsonDocument.Parse(File.ReadAllText(FilePath));
                if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("enabled", out var e))
                    return e.GetBoolean();
            }
        }
        catch { }
        return true;
    }

    public static void Save()
    {
        try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, "{\"enabled\":" + (Enabled ? "true" : "false") + "}"); }
        catch { }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, object> AttachedCores = new();
    private static readonly HashSet<string> HoverWired = new();
    private static readonly object HoverGate = new();

    public static bool MarkCore(CoreWebView2 core)
    {
        if (AttachedCores.TryGetValue(core, out _)) return false;
        AttachedCores.Add(core, new object());
        return true;
    }

    public static bool MarkHover(string tabId)
    {
        lock (HoverGate)
        {
            if (HoverWired.Contains(tabId)) return false;
            HoverWired.Add(tabId);
            return true;
        }
    }
}

public sealed partial class MainWindow
{
    private const string GestureInjectScript = @"(function(){
 if(window.__cgGestures) return; window.__cgGestures=true;
 function post(o){ try{ window.chrome.webview.postMessage(o); }catch(e){} }
 var trail=null, points=[], gesturing=false, moved=false, suppressMenu=false;
 var startX=0, startY=0, lastDir=null, dirs=[];
 function ensureTrail(){
   if(trail) return;
   trail=document.createElement('canvas');
   trail.style.cssText='position:fixed;left:0;top:0;width:100vw;height:100vh;pointer-events:none;z-index:2147483647;';
   document.documentElement.appendChild(trail);
 }
 function clearTrail(){ if(trail){ trail.remove(); trail=null; } dirs=[]; lastDir=null; points=[]; }
 function dirFrom(dx,dy){ if(Math.abs(dx)>Math.abs(dy)) return dx>0?'R':'L'; return dy>0?'D':'U'; }
 document.addEventListener('contextmenu', function(e){
   if(suppressMenu){ e.preventDefault(); e.stopPropagation(); suppressMenu=false; }
 }, true);
 document.addEventListener('mousedown', function(e){
   if(e.button!==2) return;
   gesturing=true; moved=false; startX=e.clientX; startY=e.clientY;
   points=[[e.clientX,e.clientY]]; dirs=[]; lastDir=null;
   ensureTrail();
 }, true);
 document.addEventListener('mousemove', function(e){
   if(!gesturing) return;
   var dx=e.clientX-startX, dy=e.clientY-startY;
   if(Math.abs(dx)+Math.abs(dy)>14) moved=true;
   if(trail){
     var ctx=trail.getContext('2d');
     var prev=points[points.length-1]||[startX,startY];
     ctx.strokeStyle='rgba(91,45,158,0.85)'; ctx.lineWidth=3; ctx.lineCap='round'; ctx.lineJoin='round';
     ctx.beginPath(); ctx.moveTo(prev[0],prev[1]); ctx.lineTo(e.clientX,e.clientY); ctx.stroke();
   }
   points.push([e.clientX,e.clientY]);
   if(Math.abs(dx)+Math.abs(dy)>40){
     var d=dirFrom(dx,dy);
     if(d!==lastDir){ dirs.push(d); lastDir=d; }
   }
 }, true);
 document.addEventListener('mouseup', function(e){
   if(e.button!==2 || !gesturing) return;
   gesturing=false;
   var dx=e.clientX-startX, dy=e.clientY-startY;
   var total=Math.abs(dx)+Math.abs(dy);
   var seq=dirs.join('');
   if(moved || total>30){
     suppressMenu=true; setTimeout(function(){ suppressMenu=false; }, 350);
   }
   clearTrail();
   if(!moved || total<30 || !seq) return;
   var action=null;
   if(seq==='L') action='back';
   else if(seq==='R') action='forward';
   else if(seq==='U') action='top';
   else if(seq==='D') action='bottom';
   if(action){ e.preventDefault(); e.stopPropagation(); post({__cg:'gesture', action:action, seq:seq}); }
 }, true);
 // 超级拖拽：拦截网页内的链接/图片/选中文本拖放，在新标签打开或搜索；文件拖放保持默认。
 function dragTypes(dt){ try{ return dt.types?Array.prototype.slice.call(dt.types):[]; }catch(_){ return []; } }
 document.addEventListener('dragover', function(e){
   var dt=e.dataTransfer; if(!dt) return;
   var types=dragTypes(dt);
   var hasFile=types.indexOf('Files')>=0;
   var hasLink=types.indexOf('text/uri-list')>=0 || types.indexOf('text/plain')>=0;
   if(hasFile && !hasLink) return;
   e.preventDefault(); e.stopPropagation();
   try{ dt.dropEffect='link'; }catch(_){}
 }, true);
 document.addEventListener('drop', function(e){
   var dt=e.dataTransfer; if(!dt) return;
   var types=dragTypes(dt);
   var hasFile=types.indexOf('Files')>=0;
   var uri=(dt.getData('text/uri-list')||'');
   var text=(dt.getData('text/plain')||'');
   if(hasFile && !uri && !text) return; // 拖入文件：交给网站/浏览器默认处理
   e.preventDefault(); e.stopImmediatePropagation();
   var url=uri.split('\n').map(function(s){return s.trim();}).filter(function(s){return s && s.indexOf('#')!==0;})[0]||'';
   if(url){ post({__cg:'superdrag', kind:'url', value:url}); return; }
   var t=(text||'').trim();
   if(!t) return;
   if(/^https?:\/\/\S+$/i.test(t)) post({__cg:'superdrag', kind:'url', value:t});
   else post({__cg:'superdrag', kind:'search', value:t.slice(0,2000)});
 }, true);
})();";

    private void Gestures_Attach(BrowserTab tab, CoreWebView2 core)
    {
        if (core == null) return;
        if (GesturePrefs.MarkCore(core))
        {
            core.WebMessageReceived += Gestures_OnMessage;
            if (GesturePrefs.Enabled)
            {
                try { _ = core.AddScriptToExecuteOnDocumentCreatedAsync(GestureInjectScript); }
                catch (Exception ex) { AppLog.Write("GESTURE", "注入失败：" + ex.Message); }
            }
        }
        if (tab?.Item != null && GesturePrefs.MarkHover(tab.Id))
        {
            tab.Item.PointerEntered += (_, _) => ShowTabHoverPreview(tab);
            tab.Item.PointerExited += (_, _) => HideTabHoverPreview();
        }
    }

    private Flyout tabHoverFlyout;
    private int hoverPreviewToken;

    private async void ShowTabHoverPreview(BrowserTab tab)
    {
        try
        {
            if (tab?.Item == null) return;
            HideTabHoverPreview();
            int token = ++hoverPreviewToken;
            var panel = new StackPanel { Spacing = 4, MaxWidth = 340 };
            var image = new Microsoft.UI.Xaml.Controls.Image
            {
                Height = 150,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                Visibility = Visibility.Collapsed
            };
            var thumb = new Border { CornerRadius = new CornerRadius(6), Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, 340, 150) }, Child = image, Visibility = Visibility.Collapsed };
            panel.Children.Add(thumb);
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(tab.Title) ? "新标签页" : tab.Title,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock { Text = tab.Url ?? "", Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            var flyout = new Flyout { Content = panel, AllowFocusOnInteraction = false, Placement = FlyoutPlacementMode.Bottom };
            tabHoverFlyout = flyout;
            flyout.ShowAt(tab.Item, new FlyoutShowOptions { Placement = FlyoutPlacementMode.Bottom });

            var core = tab.View?.CoreWebView2;
            if (core == null) return;
            byte[] png = await PageCapture.CaptureViewportAsync(core);
            if (token != hoverPreviewToken || tabHoverFlyout != flyout || png == null || png.Length == 0) return;
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            using (var ms = new MemoryStream(png))
                await bitmap.SetSourceAsync(ms.AsRandomAccessStream());
            image.Source = bitmap;
            thumb.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private void HideTabHoverPreview()
    {
        hoverPreviewToken++;
        try { tabHoverFlyout?.Hide(); } catch { }
        tabHoverFlyout = null;
    }

    private void Gestures_OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            string json = args.WebMessageAsJson;
            if (string.IsNullOrWhiteSpace(json)) return;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (!root.TryGetProperty("__cg", out var kindEl) || kindEl.ValueKind != JsonValueKind.String) return;
            string kind = kindEl.GetString();
            if (kind == "gesture")
            {
                string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                _ = GestureActionAsync(sender, action);
            }
            else if (kind == "superdrag")
            {
                string kd = root.TryGetProperty("kind", out var k2) ? k2.GetString() ?? "" : "";
                string val = root.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
                HandleSuperDrag(kd, val);
            }
        }
        catch { }
    }

    private async Task GestureActionAsync(CoreWebView2 core, string action)
    {
        try
        {
            switch (action)
            {
                case "back": if (core.CanGoBack) core.GoBack(); break;
                case "forward": if (core.CanGoForward) core.GoForward(); break;
                case "top": await core.ExecuteScriptAsync("window.scrollTo({top:0,behavior:'smooth'});"); break;
                case "bottom": await core.ExecuteScriptAsync("window.scrollTo({top:document.body.scrollHeight,behavior:'smooth'});"); break;
            }
        }
        catch (Exception ex) { AppLog.Write("GESTURE", ex.Message); }
    }

    private void HandleSuperDrag(string kind, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (kind == "url")
        {
            CreateTab(value);
            Status.Text = "超级拖拽：已在新标签打开链接。";
        }
        else
        {
            string q = value.Trim();
            CreateTab(SearchUrl + Uri.EscapeDataString(q));
            Status.Text = "超级拖拽：搜索 “" + (q.Length > 30 ? q.Substring(0, 30) + "…" : q) + "”。";
        }
    }

    private async Task ShowGesturesHelpAsync()
    {
        var toggle = new ToggleSwitch { Header = "启用鼠标手势与超级拖拽", IsOn = GesturePrefs.Enabled };
        toggle.Toggled += (_, _) =>
        {
            GesturePrefs.Enabled = toggle.IsOn;
            GesturePrefs.Save();
            Status.Text = "鼠标手势/超级拖拽已" + (toggle.IsOn ? "开启（新标签或刷新后完全生效）" : "关闭");
        };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(toggle);
        panel.Children.Add(new TextBlock { Text = "鼠标手势：在网页上按住右键拖动后松开——左拖后退、右拖前进、上拖回顶部、下拖到底部。原地右键单击仍是正常右键菜单。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "超级拖拽：把链接、图片或选中的文字拖到网页空白处松开，会在新标签打开链接/图片，或用默认搜索引擎搜索选中文字。拖入文件仍按网站/浏览器默认处理；个别网页应用自身的拖放上传可能被接管，如遇问题可在此关闭。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "标签悬停：鼠标停在标签页上可预览标题与网址。", TextWrapping = TextWrapping.Wrap });
        var dlg = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "鼠标手势 · 超级拖拽 · 悬停预览", Content = panel, CloseButtonText = "知道了" };
        await dlg.ShowAsync();
    }
}
