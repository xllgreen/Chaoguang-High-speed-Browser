using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Chaoguang.Desktop.Cef;
using System.Net.Http;
using System.Text.Json;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Chaoguang.Desktop;

public sealed partial class MainWindow
{
    private bool suppressSuggest;
    private int suggestHideToken;
    private static readonly HttpClient SuggestHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private const string NewTabHost = "cg.newtab";

    private sealed class SuggestOption
    {
        public string Display { get; set; }
        public string Value { get; set; }
        public Action Action { get; set; }
        public bool IsHeader { get; set; }
        public override string ToString() => Display;
    }

    // ================= 地址栏智能建议 =================
    private TranslateTransform suggestCardTransform;

    private void SetSuggestLayerVisibility(Visibility visibility)
    {
        if (SuggestLayer == null) return;
        bool wasHidden = SuggestLayer.Visibility != Visibility.Visible;
        SuggestLayer.Visibility = visibility;
        if (visibility == Visibility.Visible && wasHidden)
        {
            try
            {
                suggestCardTransform ??= new TranslateTransform { Y = -6 };
                SuggestCard.RenderTransform = suggestCardTransform;
                SuggestCard.Opacity = 0;
                var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
                AddTimeline(sb, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = -6, To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(200)),
                    EasingFunction = new Microsoft.UI.Xaml.Media.Animation.BackEase { Amplitude = 0.35, EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
                }, suggestCardTransform, "Y");
                AddTimeline(sb, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
                {
                    From = 0, To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(160)),
                    EnableDependentAnimation = true
                }, SuggestCard, "Opacity");
                sb.Begin();
            }
            catch { SuggestCard.Opacity = 1; }
        }
        else
        {
            SuggestCard.Opacity = 1;
            if (suggestCardTransform != null) suggestCardTransform.Y = 0;
        }
        UpdateCefHostBounds();
    }

    private async void Address_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressSuggest) return;
        await RefreshSuggestionsAsync();
    }

    private async Task DelayedHideSuggestionsAsync()
    {
        int token = ++suggestHideToken;
        await Task.Delay(200);
        if (token != suggestHideToken) return;
        try { SetSuggestLayerVisibility(Visibility.Collapsed); } catch { }
    }

    private void PositionSuggestLayer()
    {
        try
        {
            var transform = AddressBorder.TransformToVisual(RootGrid);
            var point = transform.TransformPoint(new Windows.Foundation.Point(0, AddressBorder.ActualHeight));
            SuggestCard.Margin = new Thickness(point.X, point.Y + 2, 0, 0);
            SuggestCard.Width = Math.Max(320, AddressBorder.ActualWidth);
        }
        catch { }
    }

    private async Task RefreshSuggestionsAsync()
    {
        try
        {
            string input = (Address.Text ?? "").Trim();
            if (!addressEditing) { SetSuggestLayerVisibility(Visibility.Collapsed); return; }
            var options = new List<SuggestOption>();
            // 地址栏聚焦时直接展示搜索记录（取代原独立的“搜索记录”工具栏按钮）。
            if (input.Length == 0)
            {
                options.Add(new SuggestOption { Display = "搜索记录", IsHeader = true });
                foreach (var q in searchQueries.Take(12))
                    options.Add(new SuggestOption { Display = "🔍 " + q, Value = q });
                if (searchQueries.Count == 0)
                    options.Add(new SuggestOption { Display = "暂无搜索记录", IsHeader = true });
                options.Add(new SuggestOption
                {
                    Display = "清除搜索记录",
                    Action = () =>
                    {
                        searchQueries.Clear();
                        _ = SaveListAsync("search-history.json", searchQueries);
                        Status.Text = "搜索记录已清除。";
                        Address.Focus(FocusState.Programmatic);
                        _ = RefreshSuggestionsAsync();
                    }
                });
                suggestHideToken++;
                SuggestList.ItemsSource = options;
                SuggestList.DisplayMemberPath = "Display";
                PositionSuggestLayer();
                SetSuggestLayerVisibility(Visibility.Visible);
                return;
            }
            bool IsUrlLike = Uri.TryCreate(input, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
                || (!input.Contains(' ') && input.Contains('.'));

            foreach (var b in bookmarks.Where(x => (x.Title ?? "").Contains(input, StringComparison.OrdinalIgnoreCase) || (x.Url ?? "").Contains(input, StringComparison.OrdinalIgnoreCase)).Take(5))
                options.Add(new SuggestOption { Display = "★ " + b.Title, Value = b.Url });
            foreach (var h in history.Where(x => (x.Title ?? "").Contains(input, StringComparison.OrdinalIgnoreCase) || (x.Url ?? "").Contains(input, StringComparison.OrdinalIgnoreCase)).Take(5))
                options.Add(new SuggestOption { Display = "↻ " + h.Title, Value = h.Url });
            foreach (var q in searchQueries.Where(x => x.Contains(input, StringComparison.OrdinalIgnoreCase)).Take(8))
                options.Add(new SuggestOption { Display = "🔍 " + q, Value = q });

            if (!IsUrlLike && input.Length >= 1)
            {
                try
                {
                    string url = "https://suggestion.baidu.com/su?wd=" + Uri.EscapeDataString(input) + "&p=3&cb=cb";
                    string text = await SuggestHttp.GetStringAsync(url);
                    int a = text.IndexOf('{'), b = text.LastIndexOf('}');
                    if (a >= 0 && b > a)
                    {
                        using var doc = JsonDocument.Parse(text.Substring(a, b - a + 1));
                        if (doc.RootElement.TryGetProperty("s", out var arr) && arr.ValueKind == JsonValueKind.Array)
                            foreach (var item in arr.EnumerateArray().Take(8))
                            {
                                string term = item.GetString();
                                if (!string.IsNullOrWhiteSpace(term)) options.Add(new SuggestOption { Display = term, Value = term });
                            }
                    }
                }
                catch { }
            }

            if (options.Count == 0) { SetSuggestLayerVisibility(Visibility.Collapsed); return; }
            suggestHideToken++;
            SuggestList.ItemsSource = options;
            SuggestList.DisplayMemberPath = "Display";
            PositionSuggestLayer();
            SetSuggestLayerVisibility(Visibility.Visible);
        }
        catch { }
    }

    private void Suggest_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SuggestOption opt || opt.IsHeader) return;
        SetSuggestLayerVisibility(Visibility.Collapsed);
        if (opt.Action != null) { opt.Action(); return; }
        suppressSuggest = true;
        Address.Text = opt.Value;
        suppressSuggest = false;
        Address.SelectionStart = Address.Text.Length;
        NavigateAddress();
    }

    // ================= 页面内悬浮查找条 =================
    private void ShowFindBar()
    {
        FindBar.Visibility = Visibility.Visible;
        FindInput.Text = "";
        FindCount.Text = "";
        FindInput.Focus(FocusState.Programmatic);
    }
    private void HideFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        try { _ = Browser?.CoreWebView2?.ExecuteScriptAsync("window.getSelection && window.getSelection().removeAllRanges();"); } catch { }
    }
    private async void FindNext_Click(object sender, RoutedEventArgs e) => await DoFindStep(false);
    private async void FindPrev_Click(object sender, RoutedEventArgs e) => await DoFindStep(true);
    private void FindClose_Click(object sender, RoutedEventArgs e) => HideFindBar();
    private async void FindInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; await DoFindStep(shift: false); }
        else if (e.Key == Windows.System.VirtualKey.Escape) { e.Handled = true; HideFindBar(); }
    }
    private async Task DoFindStep(bool shift)
    {
        string text = FindInput.Text;
        if (string.IsNullOrWhiteSpace(text)) { FindCount.Text = ""; return; }
        await RunFindAsync(text, shift);
        FindCount.Text = await CountMatchesAsync(text);
    }

    // ================= 内置新标签页（快速拨号） =================
    private void PrepareVirtualHost(CoreWebView2 core)
    {
        try
        {
            string dir = Path.Combine(appDataPath, "newtab");
            Directory.CreateDirectory(dir);
            WriteNewTabHtml();
            core.SetVirtualHostNameToFolderMapping(NewTabHost, dir, CoreWebView2HostResourceAccessKind.Allow);
        }
        catch (Exception ex) { AppLog.Write("NEWTAB", ex.Message); }
    }

    // 主题切换时重写内置新标签页；只在 CEF 已就绪后调用，不影响启动路径。
    private void WriteNewTabHtml()
    {
        try
        {
            string dir = Path.Combine(appDataPath, "newtab");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "index.html"), BuildNewTabHtml());
        }
        catch (Exception ex) { AppLog.Write("NEWTAB", ex.Message); }
    }

    private string BuildNewTabHtml()
    {
        var sites = history
            .Where(h => Uri.TryCreate(h.Url, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https"))
            .GroupBy(h => { try { return new Uri(h.Url).Host.Replace("www.", ""); } catch { return h.Url; } })
            .OrderByDescending(g => g.Count())
            .Take(12)
            .Select(g => new { host = g.Key, url = g.First().Url, title = g.First().Title });
        var cards = new System.Text.StringBuilder();
        int cardIndex = 0;
        foreach (var s in sites)
        {
            string title = string.IsNullOrWhiteSpace(s.title) ? s.host : s.title;
            cards.Append("<a class=\"card\" style=\"--i:").Append(cardIndex++).Append("\" href=\"").Append(System.Net.WebUtility.HtmlEncode(s.url)).Append("\">")
                 .Append("<div class=\"fav\">").Append(System.Net.WebUtility.HtmlEncode(s.host.Length > 0 ? s.host[..1].ToUpper() : "?")).Append("</div>")
                 .Append("<div class=\"t\">").Append(System.Net.WebUtility.HtmlEncode(title.Length > 24 ? title[..24] + "…" : title)).Append("</div>")
                 .Append("<div class=\"h\">").Append(System.Net.WebUtility.HtmlEncode(s.host)).Append("</div></a>");
        }
        if (cards.Length == 0)
            cards.Append("<div class=\"empty\">浏览一些网站后，这里会显示常用站点。</div>");
        string searchUrl = string.IsNullOrWhiteSpace(preferences.SearchUrl) ? "https://www.baidu.com/s?wd=" : preferences.SearchUrl;
        string themeAttr = preferences.Theme == 1 ? " data-theme=\"light\"" : preferences.Theme == 2 ? " data-theme=\"dark\"" : "";
        const string darkVars = ":root{--bg1:#0f2027;--bg2:#203a43;--bg3:#2c5364;--fg:#fff;--muted:rgba(255,255,255,.65);--glass:rgba(255,255,255,.10);--glass-hover:rgba(255,255,255,.18);--border:rgba(255,255,255,.16);--sheen:rgba(255,255,255,.18);--glow:rgba(255,255,255,.20);--accent:#4a90e2;--shadow:0 10px 30px rgba(0,0,0,.22);--ph:rgba(255,255,255,.62);}";
        const string lightVars = "[data-theme=\"light\"]{--bg1:#eef4fb;--bg2:#e4eef9;--bg3:#f7fafc;--fg:#1b2430;--muted:rgba(27,36,48,.62);--glass:rgba(255,255,255,.58);--glass-hover:rgba(255,255,255,.85);--border:rgba(255,255,255,.88);--sheen:rgba(255,255,255,.8);--glow:rgba(255,255,255,.65);--accent:#2f7bff;--shadow:0 10px 28px rgba(32,64,110,.10);--ph:rgba(27,36,48,.45);}";
        const string autoLightVars = "@media (prefers-color-scheme:light){:root:not([data-theme=\"dark\"]){--bg1:#eef4fb;--bg2:#e4eef9;--bg3:#f7fafc;--fg:#1b2430;--muted:rgba(27,36,48,.62);--glass:rgba(255,255,255,.58);--glass-hover:rgba(255,255,255,.85);--border:rgba(255,255,255,.88);--sheen:rgba(255,255,255,.8);--glow:rgba(255,255,255,.65);--accent:#2f7bff;--shadow:0 10px 28px rgba(32,64,110,.10);--ph:rgba(27,36,48,.45);}}";
        const string grain = "url(\"data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='120' height='120'%3E%3Cfilter id='n'%3E%3CfeTurbulence type='fractalNoise' baseFrequency='.8' numOctaves='2'/%3E%3C/filter%3E%3Crect width='100%25' height='100%25' filter='url(%23n)'/%3E%3C/svg%3E\")";
        return "<!doctype html><html lang=\"zh\"" + themeAttr + "><head><meta charset=\"utf-8\"><title>新标签页 · 晁光</title><style>" +
            darkVars + lightVars + autoLightVars +
            "body{margin:0;font-family:'Segoe UI','Microsoft YaHei',sans-serif;background:linear-gradient(135deg,var(--bg1),var(--bg2),var(--bg3));color:var(--fg);min-height:100vh;transition:background .25s,color .25s;}" +
            "body::before{content:'';position:fixed;inset:0;z-index:0;pointer-events:none;background:radial-gradient(640px circle at var(--mx,50%) var(--my,20%),var(--glow),transparent 62%);opacity:.6;animation:ambient-breathe 9s ease-in-out infinite;}" +
            "body::after{content:'';position:fixed;inset:0;z-index:0;pointer-events:none;opacity:.035;background-image:" + grain + ";}" +
            "@keyframes ambient-breathe{0%,100%{opacity:.45}50%{opacity:.72}}" +
            "@keyframes sheen-sweep{from{transform:translateX(-160%)}to{transform:translateX(160%)}}" +
            "@keyframes card-pop{from{opacity:0;transform:translateY(14px) scale(.96)}to{opacity:1;transform:none}}" +
            ".wrap{position:relative;z-index:1;max-width:900px;margin:0 auto;padding:70px 24px;}h1{font-weight:600;letter-spacing:1px;margin-bottom:28px;}" +
            "form{position:relative;overflow:hidden;display:flex;background:var(--glass);border:1px solid var(--border);border-radius:14px;padding:6px;backdrop-filter:blur(18px) saturate(160%);-webkit-backdrop-filter:blur(18px) saturate(160%);box-shadow:inset 0 1px 0 var(--sheen),inset 0 -1px 0 rgba(0,0,0,.06),var(--shadow);}" +
            "form::before{content:'';position:absolute;inset:0 auto 0 0;width:55%;background:linear-gradient(90deg,transparent,var(--sheen),transparent);pointer-events:none;transform:translateX(-160%);}" +
            "form:focus-within::before{animation:sheen-sweep 1.1s cubic-bezier(.25,.8,.25,1) 1;}" +
            "form>*{position:relative;z-index:1;}" +
            "input{flex:1;border:0;background:transparent;color:var(--fg);font-size:16px;padding:12px 14px;outline:none;}input::placeholder{color:var(--ph);}" +
            "button{border:0;border-radius:10px;padding:0 22px;background:var(--accent);color:#fff;font-size:15px;cursor:pointer;box-shadow:inset 0 1px 0 rgba(255,255,255,.28);transition:filter .15s,transform .32s cubic-bezier(.34,1.56,.64,1);}button:hover{filter:brightness(1.08);}button:active{transform:scale(.94);}" +
            ".grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:14px;margin-top:40px;}" +
            ".card{position:relative;overflow:hidden;display:block;text-decoration:none;color:var(--fg);background:var(--glass);border:1px solid var(--border);border-radius:14px;padding:16px;backdrop-filter:blur(18px) saturate(160%);-webkit-backdrop-filter:blur(18px) saturate(160%);box-shadow:inset 0 1px 0 var(--sheen),inset 0 -1px 0 rgba(0,0,0,.06),var(--shadow);animation:card-pop .46s cubic-bezier(.34,1.56,.64,1) backwards;animation-delay:calc(var(--i,0)*40ms);transition:transform .42s cubic-bezier(.34,1.56,.64,1),background .22s,box-shadow .32s;}" +
            ".card::before{content:'';position:absolute;inset:0;background:radial-gradient(220px circle at var(--gx,50%) var(--gy,0%),var(--sheen),transparent 65%);pointer-events:none;opacity:.8;}" +
            ".card::after{content:'';position:absolute;inset:auto 0 0 0;height:1px;background:linear-gradient(90deg,transparent,var(--border),transparent);pointer-events:none;opacity:.7;}" +
            ".card>*{position:relative;z-index:1;}" +
            ".card:hover{background:var(--glass-hover);transform:translateY(-3px) scale(1.02);box-shadow:inset 0 1px 0 var(--sheen),0 18px 36px rgba(0,0,0,.20);}" +
            "input:focus-visible,button:focus-visible,.card:focus-visible{outline:2px solid var(--accent);outline-offset:2px;}" +
            ".fav{width:40px;height:40px;border-radius:10px;background:var(--accent);color:#fff;display:flex;align-items:center;justify-content:center;font-size:20px;font-weight:700;margin-bottom:10px;transition:transform .42s cubic-bezier(.34,1.56,.64,1);}.card:hover .fav{transform:scale(1.08) rotate(-4deg);}" +
            ".t{font-size:14px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}.h{font-size:12px;color:var(--muted);margin-top:4px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}.empty{color:var(--muted);grid-column:1/-1;text-align:center;padding:30px;}" +
            "@media (prefers-reduced-motion:reduce){*{transition:none!important;animation:none!important;}}</style></head><body><div class=\"wrap\">" +
            "<h1>晁光高速浏览器</h1>" +
            "<form id=\"cg-nt-form\"><input id=\"cg-nt-q\" placeholder=\"搜索或输入网址\" autofocus><button type=\"submit\">搜索</button></form>" +
            "<div class=\"grid\">" + cards + "</div></div><script>" +
            "var __s=" + JsonSerializer.Serialize(searchUrl) + ";" +
            "document.addEventListener('pointermove',function(e){document.documentElement.style.setProperty('--mx',e.clientX+'px');document.documentElement.style.setProperty('--my',e.clientY+'px');});" +
            "document.querySelectorAll('.card').forEach(function(c){c.addEventListener('pointermove',function(e){var r=c.getBoundingClientRect();c.style.setProperty('--gx',(e.clientX-r.left)+'px');c.style.setProperty('--gy',(e.clientY-r.top)+'px');});});" +
            "document.getElementById('cg-nt-form').addEventListener('submit',function(e){e.preventDefault();" +
            "var v=document.getElementById('cg-nt-q').value.trim();if(!v)return;" +
            "var u=/^https?:\\/\\//i.test(v)?v:(/^[\\w-]+(\\.[\\w-]+)+(?:\\/.*)?$/.test(v)?'https://'+v:__s+encodeURIComponent(v));" +
            "location.href=u;});</script></body></html>";
    }

    // ================= 配置导入 =================
    private async Task ImportConfigurationAsync()
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            string text = await File.ReadAllTextAsync(file.Path);
            await ApplyConfigBundleJsonAsync(text);
            await ShowMessageAsync("导入完成", "配置已导入并生效。部分启动参数（安全 DNS、HTTPS、深色）建议重启浏览器后完全应用。");
        }
        catch (Exception ex) { await ShowMessageAsync("导入失败", ex.Message); }
    }

    private async Task ApplyConfigBundleJsonAsync(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.TryGetProperty("preferences", out var prefs))
        {
            var imported = JsonSerializer.Deserialize<AppPreferences>(prefs.GetRawText());
            if (imported != null)
            {
                preferences = imported;
                await SavePreferencesAsync();
                LoadPreferences();
                ApplyPreferences();
            }
        }
        if (root.TryGetProperty("bookmarks", out var bm) && bm.ValueKind == JsonValueKind.Array)
        {
            var items = JsonSerializer.Deserialize<List<BookmarkItem>>(bm.GetRawText());
            if (items != null) { bookmarks.Clear(); bookmarks.AddRange(items); await SaveListAsync("bookmarks.json", bookmarks); RefreshBookmarkBar(); }
        }
        if (root.TryGetProperty("searchHistory", out var sh) && sh.ValueKind == JsonValueKind.Array)
        {
            var items = JsonSerializer.Deserialize<List<string>>(sh.GetRawText());
            if (items != null) { searchQueries.Clear(); searchQueries.AddRange(items.Where(x => !string.IsNullOrWhiteSpace(x))); await SaveListAsync("search-history.json", searchQueries); }
        }
    }

    // 地址栏胶囊：点在 TextBox/站点按钮之外的空白边缘时聚焦并全选；点 TextBox 本身不干预（保留光标定位/选择）。
    private void AddressBorder_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        var src = e.OriginalSource as Microsoft.UI.Xaml.DependencyObject;
        if (IsVisualDescendant(src, SiteInfoButton) || IsVisualDescendant(src, Address) || IsVisualDescendant(src, AddressGoButton) || IsVisualDescendant(src, ZoomChip)) return;
        if (Address != null)
        {
            Address.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            Address.SelectAll();
        }
    }

    private static bool IsVisualDescendant(Microsoft.UI.Xaml.DependencyObject node, Microsoft.UI.Xaml.DependencyObject ancestor)
    {
        while (node != null)
        {
            if (ReferenceEquals(node, ancestor)) return true;
            node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    // ================= 阅读模式 / 截图 =================
    private async void ReadingMode_Click(object sender, RoutedEventArgs e)
    {
        var core = Browser?.CoreWebView2;
        if (core == null) return;
        const string script = @"(function(){
 if(window.__cgReading){ location.reload(); return; }
 var best=null,bestLen=0;
 document.querySelectorAll('div,section,article,main').forEach(function(d){var t=(d.innerText||'');var ps=d.querySelectorAll('p').length;var score=t.length+ps*60;if(t.length>200&&score>bestLen){bestLen=score;best=d;}});
 var cands=Array.prototype.slice.call(document.querySelectorAll('article,main,[role=main],.article,.content,#content,.post'));
 cands.sort(function(a,b){return (b.innerText||'').length-(a.innerText||'').length;});
 var el=(cands[0]&&(cands[0].innerText||'').length>300)?cands[0]:(best||document.body);
 var articleText=(el.innerText||el.textContent||'').slice(0,30000);
 window.__cgReading=true;

 var STORE='cgReaderSettings';
 var settings={fs:18,lh:1.85,theme:'sepia'};
 try{ var saved=JSON.parse(localStorage.getItem(STORE)||'{}'); if(saved){ if(typeof saved.fs==='number')settings.fs=saved.fs; if(typeof saved.lh==='number')settings.lh=saved.lh; if(saved.theme)settings.theme=saved.theme; } }catch(e){}
 function save(){ try{ localStorage.setItem(STORE, JSON.stringify(settings)); }catch(e){} }

 var themes={ sepia:'#f7f3ea', light:'#ffffff', dark:'#1e1e22' };
 var order=['sepia','light','dark'];
 var names={sepia:'护眼',light:'亮色',dark:'深色'};

 var s=document.createElement('style');s.id='cg-reading';
 var css=[
  'html,body{background:#f7f3ea!important;}',
  'body>*{visibility:hidden!important;}',
  '#__cgread{visibility:visible!important;position:absolute;left:0;top:0;width:100%;max-width:760px;margin:0 auto;padding:74px 26px 60px;box-sizing:border-box;background:var(--bg,#f7f3ea);color:var(--fg,#2b2b2b);line-height:var(--lh,1.85);font-size:var(--fs,18px);}',
  '#__cgread *{visibility:visible!important;background:transparent!important;color:inherit!important;}',
  '#__cgread img{max-width:100%;}',
  '#__cgread a{text-decoration:underline;}',
  '#__cgread[data-theme=sepia]{--bg:#f7f3ea;--fg:#2b2b2b;--bar:#efe6d2;--border:#e0d4ba;--btn:#fff8ec;}',
  '#__cgread[data-theme=light]{--bg:#ffffff;--fg:#222222;--bar:#f4f6fa;--border:#e3e6ea;--btn:#ffffff;}',
  '#__cgread[data-theme=dark]{--bg:#1e1e22;--fg:#e4e4e4;--bar:#26262c;--border:#34343c;--btn:#2f2f37;}',
  '#__cgarticle p,#__cgarticle div,#__cgarticle li,#__cgarticle td,#__cgarticle th,#__cgarticle blockquote,#__cgarticle dd,#__cgarticle figcaption{font-size:1em!important;line-height:inherit!important;}',
  '#__cgarticle h1{font-size:1.55em!important;line-height:1.3!important;}',
  '#__cgarticle h2{font-size:1.35em!important;line-height:1.3!important;}',
  '#__cgarticle h3{font-size:1.18em!important;line-height:1.35!important;}',
  '#__cgarticle h4,#__cgarticle h5,#__cgarticle h6{font-size:1.05em!important;}',
  '#__cgread #__cgbar{position:fixed;top:0;left:50%;transform:translateX(-50%);width:100%;max-width:760px;z-index:2147483646;display:flex;flex-wrap:wrap;align-items:center;gap:6px;padding:8px 12px;box-sizing:border-box;background:var(--bar,#efe6d2)!important;border-bottom:1px solid var(--border,#e0d4ba)!important;}',
  '#__cgread #__cgbar .cg-title{font-weight:600;margin-right:auto;font-size:13px;opacity:.85;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;max-width:38%;color:var(--fg)!important;}',
  '#__cgread #__cgbar button{font:inherit;font-size:13px;padding:5px 10px;border-radius:6px;cursor:pointer;background:var(--btn,#fff8ec)!important;color:var(--fg,#2b2b2b)!important;border:1px solid var(--border,#e0d4ba)!important;}',
  '#__cgread #__cgbar button:hover{filter:brightness(0.97);}',
  '#__cgprogress{position:absolute;left:0;bottom:-1px;height:3px;width:0;background:#2f7bff;z-index:2147483647;}',
  '@media(max-width:640px){ #__cgread{padding-top:108px;} #__cgread #__cgbar .cg-title{display:none;} }'
 ].join('');
 s.textContent=css;
 document.documentElement.appendChild(s);

 var wrap=document.createElement('div');wrap.id='__cgread';
 var barHTML=`<div id='__cgbar'><span class='cg-title'>阅读模式</span><button id='__cgExit' type='button'>退出</button><button id='__cgFMinus' type='button'>A-</button><button id='__cgFPlus' type='button'>A+</button><button id='__cgLh' type='button'>行距</button><button id='__cgTheme' type='button'>主题</button><button id='__cgSpeak' type='button'>朗读</button><div id='__cgprogress'></div></div>`;
 wrap.innerHTML=barHTML;
 var article=document.createElement('div');
 article.id='__cgarticle';
 article.innerHTML=el.innerHTML;
 wrap.appendChild(article);
 wrap.setAttribute('data-theme',settings.theme);
 document.body.appendChild(wrap);

 article.style.setProperty('--fs',settings.fs+'px');
 article.style.setProperty('--lh',settings.lh);
 wrap.style.setProperty('--fs',settings.fs+'px');
 wrap.style.setProperty('--lh',settings.lh);

 function $(id){return document.getElementById(id);}
 function applyTheme(t){ if(!themes[t])t='sepia'; settings.theme=t; wrap.setAttribute('data-theme',t); var bg=themes[t]; try{document.documentElement.style.setProperty('background',bg,'important');document.body.style.setProperty('background',bg,'important');}catch(e){} var tb=$('__cgTheme'); if(tb)tb.textContent='主题:'+names[t]; save(); }
 function applyFs(){ article.style.setProperty('--fs',settings.fs+'px'); wrap.style.setProperty('--fs',settings.fs+'px'); save(); }
 function applyLh(){ article.style.setProperty('--lh',settings.lh); wrap.style.setProperty('--lh',settings.lh); var lb=$('__cgLh'); if(lb)lb.textContent='行距 '+settings.lh; save(); }

 var speaking=false;
 function setSpeakBtn(){ var b=$('__cgSpeak'); if(b)b.textContent=speaking?'停止':'朗读'; }
 function stopSpeak(){ try{speechSynthesis.cancel();}catch(e){} speaking=false; setSpeakBtn(); }
 function toggleSpeak(){
   if(speaking){ stopSpeak(); return; }
   var text=articleText; if(!text)return;
   try{
     speechSynthesis.cancel();
     var u=new SpeechSynthesisUtterance(text);
     var cjk=(text.match(/[\u4e00-\u9fff]/g)||[]).length;
     var letters=(text.match(/[a-zA-Z]/g)||[]).length;
     u.lang=(cjk>=letters)?'zh-CN':'en-US';
     u.onend=function(){speaking=false;setSpeakBtn();};
     u.onerror=function(){speaking=false;setSpeakBtn();};
     speaking=true; setSpeakBtn(); speechSynthesis.speak(u);
   }catch(e){ speaking=false; setSpeakBtn(); }
 }

 $('__cgExit').addEventListener('click',function(){ location.reload(); });
 $('__cgFMinus').addEventListener('click',function(){ settings.fs=Math.max(12,settings.fs-1); applyFs(); });
 $('__cgFPlus').addEventListener('click',function(){ settings.fs=Math.min(30,settings.fs+1); applyFs(); });
 $('__cgLh').addEventListener('click',function(){ var seq=[1.5,1.85,2.2]; var i=seq.indexOf(settings.lh); if(i<0)i=1; settings.lh=seq[(i+1)%seq.length]; applyLh(); });
 $('__cgTheme').addEventListener('click',function(){ var i=order.indexOf(settings.theme); if(i<0)i=0; applyTheme(order[(i+1)%order.length]); });
 $('__cgSpeak').addEventListener('click',toggleSpeak);

 applyTheme(settings.theme);
 applyLh();

 var progress=$('__cgprogress');
 function onScroll(){ var de=document.documentElement; var max=de.scrollHeight-de.clientHeight; var ratio=max>0?de.scrollTop/max:0; if(progress)progress.style.width=(Math.max(0,Math.min(1,ratio))*100)+'%'; }
 window.addEventListener('scroll',onScroll,{passive:true});
 onScroll();
 window.scrollTo(0,0);
})();";
        try { await core.ExecuteScriptAsync(script); } catch (Exception ex) { Status.Text = "阅读模式失败：" + ex.Message; }
    }

    private async void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        // 右键菜单 / 更多工具 → 三模式截图（网页区域 / 屏幕区域 / 整页）→ 标注·OCR·保存，不再直接另存为结束。
        try { await StartScreenshotFlowAsync(); }
        catch (Exception ex) { await ShowMessageAsync("截图失败", ex.Message); }
    }

    // ================= 网页右键菜单 =================
    // 不设置 e.Handled：WebView2 继续原生渲染菜单并按 CommandId 路由命令，
    // 复制 / 粘贴 / 返回 / 刷新 / 另存为 / 打印 / 扩展 / 查看源代码 / 检查 等条目与图标、
    // 扩展注入项、剪贴板与用户激活全部保持系统原生行为；这里仅补充“二维码 / 截图”两个自定义命令。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, object> contextMenuWired = new();

    private void AttachContextMenu(CoreWebView2 core)
    {
        if (core == null) return;
        if (contextMenuWired.TryGetValue(core, out _)) return;
        contextMenuWired.Add(core, new object());
        core.ContextMenuRequested += Core_ContextMenuRequested;
    }

    private void Core_ContextMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        try
        {
            var items = e.MenuItems;
            var env = sender?.Environment;
            if (items == null || env == null) return;

            var qr = env.CreateContextMenuItem("为此页面创建 QR Code", null, CoreWebView2ContextMenuItemKind.Command);
            var shot = env.CreateContextMenuItem("截图", null, CoreWebView2ContextMenuItemKind.Command);
            qr.CustomItemSelected += (_, _) => { try { QrCode_Click(null, null); } catch { } };
            shot.CustomItemSelected += (_, _) => { try { Screenshot_Click(null, null); } catch { } };

            // 尽量插到“扩展项 / 查看源代码 / 检查”这一组之前，贴近指定顺序；找不到锚点则追加到末尾。
            int anchor = -1;
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it == null) continue;
                string name = it.Name ?? string.Empty;
                if (name == "extension" || name == "viewSource" || name == "viewPageSource" ||
                    name == "inspect" || name == "inspectElement")
                {
                    anchor = i;
                    break;
                }
            }

            if (anchor < 0)
            {
                items.Add(env.CreateContextMenuItem(string.Empty, null, CoreWebView2ContextMenuItemKind.Separator));
                items.Add(qr);
                items.Add(shot);
                return;
            }

            // 锚点前若已有分隔线就复用，避免出现两条相邻分隔线；否则在前面补一条。
            bool hasSeparatorBefore = anchor > 0 && items[anchor - 1] != null &&
                items[anchor - 1].Kind == CoreWebView2ContextMenuItemKind.Separator;
            int pos = anchor;
            if (!hasSeparatorBefore && anchor > 0)
            {
                items.Insert(pos, env.CreateContextMenuItem(string.Empty, null, CoreWebView2ContextMenuItemKind.Separator));
                pos++;
            }
            items.Insert(pos, qr);
            items.Insert(pos + 1, shot);
        }
        catch (Exception ex)
        {
            // 任何定制失败都不设置 Handled，WebView2 仍会显示默认右键菜单，保证右键始终可用。
            System.Diagnostics.Debug.WriteLine("自定义右键菜单失败：" + ex.Message);
        }
    }

    // ================= 启动参数：HTTPS 升级 / 安全 DNS / 强制深色 =================
    private bool ForceDarkActiveNow()
    {
        if (!preferences.ForceDark) return false;
        if (preferences.ForceDarkMode != "schedule") return true;
        if (!TimeOnly.TryParse(preferences.ForceDarkStart, out var start) || !TimeOnly.TryParse(preferences.ForceDarkEnd, out var end)) return true;
        var now = DateTime.Now.TimeOfDay;
        if (start <= end) return now >= start.ToTimeSpan() && now <= end.ToTimeSpan();
        return now >= start.ToTimeSpan() || now <= end.ToTimeSpan(); // 跨午夜
    }

    private string BuildBrowserArguments()
    {
        var args = new List<string>();
        if (preferences.HttpsUpgrade) args.Add("--https-upgrades=1");
        if (preferences.CookiePolicy == "thirdparty") args.Add("--block-third-party-cookies");
        if (preferences.SecureDns)
        {
            args.Add("--dns-over-https-mode=secure");
            args.Add("--dns-over-https-templates=" + preferences.DnsTemplate);
        }
        if (ForceDarkActiveNow()) args.Add("--force-dark-mode");
        // 仅诊断用途：显式设置环境变量时开启 CDP 调试端口，排查扩展页面渲染问题。
        string cdpPort = Environment.GetEnvironmentVariable("CHAOGUANG_CDP_PORT");
        if (!string.IsNullOrWhiteSpace(cdpPort)) args.Add("--remote-debugging-port=" + cdpPort.Trim());
        return string.Join(" ", args);
    }

    private void ApplyPageEnhancementsToAllTabs()
    {
        foreach (var tab in browserTabs.ToArray())
            ApplyPageEnhancements(tab.View?.CoreWebView2);
    }

    private async void ApplyPageEnhancements(CoreWebView2 core)
    {
        if (core == null) return;
        try
        {
            string host = "";
            try { host = new Uri(core.Source).Host; } catch { }
            if (preferences.PerSiteZoom && !string.IsNullOrEmpty(host) && preferences.SiteZoom.TryGetValue(host, out double zoom) && zoom > 0)
            {
                zoomPercent = (int)Math.Round(zoom * 100);
                await core.ExecuteScriptAsync("document.body.style.zoom='" + zoom.ToString(System.Globalization.CultureInfo.InvariantCulture) + "';");
            }
            else zoomPercent = 100;
            UpdateZoomChipVisibility();

            bool dark = ForceDarkActiveNow();
            string darkScript = "(function(){var old=document.getElementById('cg-dark');if(old)old.remove();" +
                (dark ? "var s=document.createElement('style');s.id='cg-dark';s.textContent='html{filter:invert(1) hue-rotate(180deg);}img,video,canvas{filter:invert(1) hue-rotate(180deg);}';(document.head||document.documentElement).appendChild(s);" : "") +
                "})();";
            await core.ExecuteScriptAsync(darkScript);
        }
        catch { }
    }

    // ================= 标签页搜索 / 静音 / 画中画 =================
    private async void ShowTabSearch()
    {
        var box = new TextBox { PlaceholderText = "输入标签标题或网址筛选" };
        var list = new ListView { MinHeight = 280, MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single };
        void Fill(string filter)
        {
            list.Items.Clear();
            foreach (var tab in browserTabs)
            {
                string label = (tab.Hibernated ? "[已休眠] " : "") + tab.Title + "  ·  " + tab.Url;
                if (string.IsNullOrWhiteSpace(filter) || label.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    list.Items.Add(label);
            }
        }
        Fill("");
        box.TextChanged += (_, _) => Fill(box.Text);
        var panel = new StackPanel { Spacing = 8, MinWidth = 460 };
        panel.Children.Add(box); panel.Children.Add(list);
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "搜索标签页", Content = panel, CloseButtonText = "关闭" };
        list.ItemClick += (_, e) =>
        {
            int index = list.SelectedIndex;
            var filtered = browserTabs.Where(t =>
            {
                string label = (t.Hibernated ? "[已休眠] " : "") + t.Title + "  ·  " + t.Url;
                return string.IsNullOrWhiteSpace(box.Text) || label.Contains(box.Text, StringComparison.OrdinalIgnoreCase);
            }).ToList();
            if (index >= 0 && index < filtered.Count) { Tabs.SelectedItem = filtered[index].Item; dialog.Hide(); }
        };
        await dialog.ShowAsync();
    }

    // ================= 命令面板（Ctrl+K） =================
    private sealed class PaletteEntry
    {
        public string Glyph;
        public string Title;
        public string Sub;
        public string Group;
        public Action Run;
    }

    private async void ShowCommandPalette()
    {
        var all = BuildPaletteEntries();
        var box = new TextBox { PlaceholderText = "搜索标签、书签、历史、稍后读、设置与动作…" };
        var list = new ListView
        {
            MinHeight = 300,
            MaxHeight = 430,
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true
        };
        var hint = new TextBlock { Text = "↑↓ 选择 · Enter 执行 · Esc 关闭", FontSize = 12, Opacity = 0.6 };
        var panel = new StackPanel { Spacing = 8, MinWidth = 580 };
        panel.Children.Add(box);
        panel.Children.Add(list);
        panel.Children.Add(hint);

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "命令面板",
            Content = panel,
            CloseButtonText = "关闭"
        };

        List<PaletteEntry> view = new();

        void Render(string query)
        {
            view = FilterPalette(all, query);
            list.Items.Clear();
            foreach (var en in view)
                list.Items.Add(MakePaletteRow(en));
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }

        void Execute(PaletteEntry en)
        {
            if (en?.Run == null) return;
            var run = en.Run;
            try { dialog.Hide(); } catch { }
            RunAfterDialogCloses(() =>
            {
                try { run(); }
                catch (Exception ex) { Status.Text = "命令执行失败：" + ex.Message; }
            });
        }

        box.TextChanged += (_, _) => Render(box.Text);
        list.ItemClick += (_, e) =>
        {
            int idx = list.SelectedIndex;
            var en = (idx >= 0 && idx < view.Count)
                ? view[idx]
                : (e.ClickedItem as FrameworkElement)?.Tag as PaletteEntry;
            Execute(en);
        };
        box.KeyDown += (_, e) =>
        {
            int count = list.Items.Count;
            if (e.Key == Windows.System.VirtualKey.Down)
            {
                if (count > 0)
                {
                    int i = Math.Min(Math.Max(list.SelectedIndex, 0) + 1, count - 1);
                    list.SelectedIndex = i;
                    list.ScrollIntoView(list.Items[i]);
                }
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Up)
            {
                if (count > 0)
                {
                    int i = Math.Max(list.SelectedIndex - 1, 0);
                    list.SelectedIndex = i;
                    list.ScrollIntoView(list.Items[i]);
                }
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Enter)
            {
                int i = list.SelectedIndex;
                var en = (i >= 0 && i < view.Count) ? view[i] : view.FirstOrDefault();
                Execute(en);
                e.Handled = true;
            }
            else if (e.Key == Windows.System.VirtualKey.Escape)
            {
                try { dialog.Hide(); } catch { }
                e.Handled = true;
            }
        };

        Render("");
        try { await dialog.ShowAsync(); } catch { }
    }

    private static FrameworkElement MakePaletteRow(PaletteEntry en)
    {
        var grid = new Grid { Padding = new Thickness(10, 7, 10, 7), Tag = en };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon
        {
            Glyph = string.IsNullOrWhiteSpace(en.Glyph) ? "\uE721" : en.Glyph,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(icon, 0);
        var sp = new StackPanel { Spacing = 2 };
        sp.Children.Add(new TextBlock { Text = en.Title ?? "", TextWrapping = TextWrapping.NoWrap });
        if (!string.IsNullOrWhiteSpace(en.Sub))
            sp.Children.Add(new TextBlock { Text = en.Sub, FontSize = 12, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(sp, 1);
        grid.Children.Add(icon);
        grid.Children.Add(sp);
        return grid;
    }

    private static List<PaletteEntry> FilterPalette(List<PaletteEntry> all, string query)
    {
        var tokens = (query ?? "").Trim().ToLowerInvariant()
            .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<PaletteEntry> src = all;
        if (tokens.Length > 0)
        {
            src = all.Where(en =>
            {
                string hay = ((en.Title ?? "") + " " + (en.Sub ?? "") + " " + (en.Group ?? "")).ToLowerInvariant();
                return tokens.All(t => hay.Contains(t));
            });
        }
        return src.OrderByDescending(en => PaletteScore(en, tokens))
                  .ThenBy(en => en.Title, StringComparer.OrdinalIgnoreCase)
                  .Take(40)
                  .ToList();
    }

    private static int PaletteScore(PaletteEntry en, string[] tokens)
    {
        if (tokens.Length == 0) return 0;
        string title = (en.Title ?? "").ToLowerInvariant();
        string sub = (en.Sub ?? "").ToLowerInvariant();
        string group = (en.Group ?? "").ToLowerInvariant();
        int score = 0;
        foreach (var t in tokens)
        {
            if (title.StartsWith(t, StringComparison.Ordinal)) score += 100;
            else if (title.Contains(t)) score += 50;
            else if (sub.Contains(t)) score += 20;
            else if (group.Contains(t)) score += 10;
        }
        return score;
    }

    private List<PaletteEntry> BuildPaletteEntries()
    {
        var list = new List<PaletteEntry>();
        void AddAction(string title, string sub, string glyph, Action run) =>
            list.Add(new PaletteEntry { Group = "动作", Title = title, Sub = sub, Glyph = glyph, Run = run });

        AddAction("新建标签页", "Ctrl+T", "\uE710", () => InvokeShortcut("newTab"));
        AddAction("关闭当前标签", "Ctrl+W", "\uE711", () => InvokeShortcut("closeTab"));
        AddAction("恢复关闭的标签", "Ctrl+Shift+T", "\uE72C", () => InvokeShortcut("reopenTab"));
        AddAction("聚焦地址栏", "Ctrl+L", "\uE8AD", () => InvokeShortcut("focusAddress"));
        AddAction("收藏当前页", "Ctrl+D", "\uE734", () => InvokeShortcut("bookmark"));
        AddAction("历史记录", "Ctrl+H", "\uE81C", () => InvokeShortcut("history"));
        AddAction("网页查找", "Ctrl+F", "\uE721", () => InvokeShortcut("find"));
        AddAction("下载中心", "Ctrl+J", "\uE896", () => InvokeShortcut("downloads"));
        AddAction("下一个标签", "Ctrl+Tab", "\uE74B", () => InvokeShortcut("nextTab"));
        AddAction("上一个标签", "Ctrl+Shift+Tab", "\uE74A", () => InvokeShortcut("prevTab"));
        AddAction("AI 侧边助手", "多接口 / 多模型 / 历史对话", "\uE99A", () => ShowAiSidebar());
        AddAction("翻译选中文本 / 朗读", "划词翻译，复用已配置 AI", "\uE774", () => _ = TranslateSelectionAsync());
        AddAction("隐私与站点数据", "Cookie / 权限 / 拦截 / 清理", "\uE72E", () => _ = ShowPrivacyDashboardAsync());
        AddAction("上网时长统计", "按域名 / 按天与每日提醒", "\uE9D9", () => _ = ShowUsageStatsAsync());
        AddAction("稍后读 / 本地知识库", "剪藏与阅读列表", "\uE8F1", () => _ = ShowReadLaterAsync());
        AddAction("网页截图", "截图与标注", "\uE871", () => Screenshot_Click(null, null));
        AddAction("阅读模式", "精简当前页排版", "\uE736", () => ReadingMode_Click(null, null));
        AddAction("标签页搜索", "只搜索已打开的标签", "\uE71E", () => ShowTabSearch());
        AddAction("标签页组管理…", "分组着色 / 折叠 / 整组关闭", "\uE7C1", () => _ = ShowManageTabGroupsAsync());
        AddAction("浏览器设置", "全部选项", "\uE713", () => ShowSettings());
        AddAction("导出稍后读知识库（Markdown）", "把全部剪藏导出为 .md 文件", "\uE8F1", () => _ = ExportReadLaterMarkdownAsync());
        AddAction("新建容器标签…", "多账号隔离 / 独立登录环境", "\uE7C8", () => _ = NewContainerAsync());
        AddAction("管理容器…", "打开或删除隔离容器", "\uE7C8", () => _ = ManageContainersAsync());
        AddAction("保存当前会话为工作区…", "按项目保存标签组与容器组合", "\uE8A5", () => _ = SaveCurrentAsWorkspaceAsync());
        AddAction("工作区 / 项目会话切换…", "一键切换已保存的标签组与容器", "\uE8F1", () => _ = ShowWorkspacesAsync());

        AddAction("验证器与安全审计", "TOTP 动态码与密码库弱密码/重复密码审计", "\uE72E", () => _ = ShowTotpAuditAsync());
        AddAction("网页快照（HTML 单文件）", "保存当前页为单文件 HTML", "\uE8A5", () => _ = SavePageSnapshotAsync());
        AddAction("完整网页归档（MHTML）", "含图片样式的单文件快照，防链接失效", "\uE8A5", () => _ = SavePageMhtmlAsync());
        AddAction("导出当前页为 PDF", "CEF 打印为 PDF", "\uE8AD", () => _ = ExportCurrentPagePdfAsync());
        AddAction("本地知识库问答", "基于稍后读的 AI 问答（带引用）", "\uE8F1", () => _ = ReadLaterAskAiAsync());
        AddAction("用户脚本与网址改写", "默认关闭的脚本与改写规则管理", "\uE7B8", () => _ = ShowUserscriptsAsync());

        foreach (var tab in browserTabs)
        {
            var t = tab;
            list.Add(new PaletteEntry
            {
                Group = "标签页",
                Title = (t.Hibernated ? "[已休眠] " : "") + (string.IsNullOrWhiteSpace(t.Title) ? t.Url : t.Title),
                Sub = t.Url,
                Glyph = "\uE81C",
                Run = () => { try { Tabs.SelectedItem = t.Item; } catch { } }
            });
        }

        foreach (var b in bookmarks)
        {
            var bm = b;
            list.Add(new PaletteEntry
            {
                Group = "书签",
                Title = bm.Title,
                Sub = bm.Url,
                Glyph = "\uE734",
                Run = () => CreateTab(bm.Url)
            });
        }

        foreach (var h in history.Take(150))
        {
            var hi = h;
            list.Add(new PaletteEntry
            {
                Group = "历史",
                Title = string.IsNullOrWhiteSpace(hi.Title) ? hi.Url : hi.Title,
                Sub = hi.Url,
                Glyph = "\uE81C",
                Run = () => CreateTab(hi.Url)
            });
        }

        try
        {
            foreach (var r in ReadLaterStore.Load().Take(200))
            {
                var ri = r;
                list.Add(new PaletteEntry
                {
                    Group = "稍后读",
                    Title = ri.Title,
                    Sub = ri.Url,
                    Glyph = "\uE8F1",
                    Run = () => CreateTab(ri.Url)
                });
            }
        }
        catch { }

        try
        {
            foreach (var c in ContainerStore.Load())
            {
                var cc = c;
                list.Add(new PaletteEntry
                {
                    Group = "容器",
                    Title = "打开容器标签：" + cc.Name,
                    Sub = "独立 Cookie / 登录环境",
                    Glyph = "\uE7C8",
                    Run = () => _ = OpenContainerTabAsync(cc)
                });
            }
        }
        catch { }



        return list;
    }

    // ================= 稍后读知识库导出（Markdown） =================
    private async Task ExportReadLaterMarkdownAsync()
    {
        var items = ReadLaterStore.Load();
        if (items == null || items.Count == 0)
        {
            await ShowMessageAsync("导出知识库", "稍后读 / 本地知识库为空，没有可导出的内容。");
            return;
        }

        var picker = new Windows.Storage.Pickers.FileSavePicker();
        try { WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this)); } catch { }
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
        picker.FileTypeChoices.Add("Markdown", new List<string> { ".md" });
        picker.SuggestedFileName = "chaoguang-readlater-" + DateTime.Now.ToString("yyyyMMdd");

        Windows.Storage.StorageFile file;
        try { file = await picker.PickSaveFileAsync(); }
        catch (Exception ex) { await ShowMessageAsync("导出知识库", "选择保存位置失败：" + ex.Message); return; }
        if (file == null) return;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("# 晁光高速浏览器 · 稍后读知识库导出");
        sb.AppendLine();
        sb.AppendLine("> 导出时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + "　共 " + items.Count + " 条");
        sb.AppendLine();
        foreach (var it in items)
        {
            sb.AppendLine("## " + (string.IsNullOrWhiteSpace(it.Title) ? "(无标题)" : it.Title));
            if (!string.IsNullOrWhiteSpace(it.Url)) sb.AppendLine("- 来源：" + it.Url);
            sb.AppendLine("- 收藏时间：" + it.SavedAt.ToString("yyyy-MM-dd HH:mm"));
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(it.Excerpt))
            {
                sb.AppendLine("> " + it.Excerpt.Replace("\r", " ").Replace("\n", " "));
                sb.AppendLine();
            }
            sb.AppendLine(it.Content ?? "");
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
        }

        try
        {
            await Windows.Storage.FileIO.WriteTextAsync(file, sb.ToString());
            Status.Text = "已导出 " + items.Count + " 条到 " + file.Path;
            await ShowMessageAsync("导出成功", "已导出 " + items.Count + " 条稍后读到：\n" + file.Path);
        }
        catch (Exception ex) { await ShowMessageAsync("导出失败", ex.Message); }
    }

    // ================= 可解释隐私面板 =================
    private static TextBlock MakePrivacyHeader(string text) => new TextBlock
    {
        Text = text,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Margin = new Thickness(0, 8, 0, 0),
        TextWrapping = TextWrapping.Wrap
    };

    private async Task ShowPrivacyDashboardAsync()
    {
        CoreWebView2 core = null;
        string host = null, origin = null;
        try
        {
            var selectedItem = Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem;
            var tab = browserTabs.FirstOrDefault(t => t.Item == selectedItem);
            core = tab?.View?.CoreWebView2;
            if (core != null && Uri.TryCreate(core.Source, UriKind.Absolute, out var u)
                && (u.Scheme == "http" || u.Scheme == "https"))
            {
                host = u.Host;
                origin = u.GetLeftPart(UriPartial.Authority);
            }
        }
        catch { }

        ContentDialog dialog = null;
        var panel = new StackPanel { Spacing = 10, MinWidth = 540 };

        panel.Children.Add(new TextBlock
        {
            Text = host == null ? "当前没有可管理的网页站点（请在普通网页标签中打开此面板）。" : "当前站点：" + host,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var globalBlock = new ToggleSwitch { Header = "全局广告 / 跟踪拦截（内置与自定义规则）", IsOn = AdBlocker.Enabled };
        globalBlock.Toggled += async (_, _) =>
        {
            AdBlocker.Enabled = globalBlock.IsOn;
            preferences.AdBlockEnabled = globalBlock.IsOn;
            await SavePreferencesAsync();
            Status.Text = globalBlock.IsOn ? "已开启广告 / 跟踪拦截。" : "已关闭广告 / 跟踪拦截（含自定义规则）。";
        };
        panel.Children.Add(globalBlock);

        var siteBlock = new ToggleSwitch
        {
            Header = "对此站点启用拦截（关闭即临时放行本站）",
            IsOn = host != null && !IsAdBlockException(host),
            IsEnabled = host != null
        };
        siteBlock.Toggled += async (_, _) =>
        {
            if (host == null) return;
            var list = preferences.AdBlockExceptions ??= new List<string>();
            string h = host.Trim().ToLowerInvariant();
            if (siteBlock.IsOn)
            {
                list.RemoveAll(a =>
                {
                    var x = (a ?? string.Empty).Trim().ToLowerInvariant();
                    return x.Length > 0 && (h == x || h.EndsWith("." + x, StringComparison.Ordinal));
                });
                Status.Text = "已对 " + host + " 恢复拦截。";
            }
            else
            {
                if (!list.Any(a => string.Equals((a ?? string.Empty).Trim(), h, StringComparison.OrdinalIgnoreCase)))
                    list.Add(h);
                Status.Text = "已对 " + host + " 临时放行（不拦截）。";
            }
            await SavePreferencesAsync();
            AdBlocker.UserExceptions = preferences.AdBlockExceptions ?? new List<string>();
            if (core != null)
            {
                try
                {
                    // 重新注册后续导航使用的引导（最新放行名单），并立即在当前文档应用一次。
                    await AdBlocker.RegisterHidingScriptAsync(core);
                    await core.ExecuteScriptAsync(AdBlocker.BuildHidingBootstrap());
                }
                catch { }
            }
        };
        panel.Children.Add(siteBlock);

        panel.Children.Add(MakePrivacyHeader("Cookie 与站点数据"));
        int cookieCount = 0;
        var cookieInfo = new TextBlock { Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        if (host == null)
        {
            cookieInfo.Text = "—";
        }
        else
        {
            try
            {
                var cookies = await core.CookieManager.GetCookiesAsync(origin);
                cookieCount = cookies?.Count ?? 0;
                cookieInfo.Text = "此站点 Cookie：" + cookieCount + " 个";
            }
            catch
            {
                cookieInfo.Text = "无法读取此站点 Cookie。";
            }
        }
        panel.Children.Add(cookieInfo);

        var cookieButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var delSiteCookies = new Button { Content = "删除本站 Cookie", IsEnabled = core != null && origin != null && cookieCount > 0 };
        delSiteCookies.Click += async (_, _) =>
        {
            if (core == null || origin == null) return;
            try
            {
                var cookies = await core.CookieManager.GetCookiesAsync(origin);
                int n = 0;
                foreach (var c in cookies)
                {
                    try { core.CookieManager.DeleteCookie(c); n++; } catch { }
                }
                cookieInfo.Text = "已删除 " + n + " 个本站 Cookie。";
                delSiteCookies.IsEnabled = false;
                Status.Text = "已清除本站 Cookie。";
            }
            catch (Exception ex) { Status.Text = "清除本站 Cookie 失败：" + ex.Message; }
        };
        var delAllCookies = new Button { Content = "清空所有 Cookie", IsEnabled = core != null };
        delAllCookies.Click += (_, _) =>
        {
            try
            {
                ClearAllCookies(core);
                cookieInfo.Text = "已清空全部 Cookie。";
                delSiteCookies.IsEnabled = false;
                Status.Text = "已清空所有 Cookie。";
            }
            catch (Exception ex) { Status.Text = "清空 Cookie 失败：" + ex.Message; }
        };
        cookieButtons.Children.Add(delSiteCookies);
        cookieButtons.Children.Add(delAllCookies);
        panel.Children.Add(cookieButtons);

        panel.Children.Add(MakePrivacyHeader("此站点已记住的权限"));
        var permHost = new StackPanel { Spacing = 6 };
        panel.Children.Add(permHost);

        void RenderPerms()
        {
            permHost.Children.Clear();
            var rules = LoadPermissionRules();
            List<KeyValuePair<string, bool>> mine;
            if (string.IsNullOrEmpty(origin))
                mine = new List<KeyValuePair<string, bool>>();
            else
                mine = rules.Where(kv => kv.Key.StartsWith(origin + "|", StringComparison.OrdinalIgnoreCase)).ToList();

            if (mine.Count == 0)
            {
                permHost.Children.Add(new TextBlock
                {
                    Text = host == null ? "没有可显示的站点权限。" : "此站点没有已记住的权限选择；新的权限请求会在弹出询问时由你决定。",
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var kv in mine)
            {
                string kind = kv.Key.Contains("|") ? kv.Key.Substring(kv.Key.LastIndexOf('|') + 1) : kv.Key;
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var tb = new TextBlock { Text = kind + "：" + (kv.Value ? "允许" : "拒绝"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(tb, 0);
                var del = new Button { Content = "移除" };
                Grid.SetColumn(del, 1);
                string keyToRemove = kv.Key;
                del.Click += async (_, _) =>
                {
                    try
                    {
                        var all = LoadPermissionRules();
                        all.Remove(keyToRemove);
                        await SaveListAsync("permissions.json", all.Select(p => new PermissionRule { Key = p.Key, Allow = p.Value }));
                        RenderPerms();
                        Status.Text = "已移除该权限规则。";
                    }
                    catch (Exception ex) { Status.Text = "移除权限失败：" + ex.Message; }
                };
                row.Children.Add(tb);
                row.Children.Add(del);
                permHost.Children.Add(row);
            }
        }
        RenderPerms();

        var clearAllPerm = new Button { Content = "清除全部已记住的站点权限" };
        clearAllPerm.Click += async (_, _) =>
        {
            try
            {
                await SaveListAsync("permissions.json", new List<PermissionRule>());
                RenderPerms();
                Status.Text = "已清除全部站点权限规则。";
            }
            catch (Exception ex) { Status.Text = "清除权限失败：" + ex.Message; }
        };
        panel.Children.Add(clearAllPerm);

        panel.Children.Add(MakePrivacyHeader("最近拦截记录（规则调试）"));
        var blockInfo = new TextBlock { Opacity = 0.8, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(blockInfo);
        var blockHost = new StackPanel { Spacing = 4 };
        panel.Children.Add(blockHost);

        void RenderBlocks()
        {
            blockHost.Children.Clear();
            var blocks = AdBlocker.RecentBlocks;
            IEnumerable<AdBlocker.BlockRecord> viewBlocks = blocks;
            if (host != null)
            {
                viewBlocks = blocks.Where(b =>
                    string.Equals(b.Host, host, StringComparison.OrdinalIgnoreCase) ||
                    b.Host.EndsWith("." + host, StringComparison.OrdinalIgnoreCase));
            }
            var items = viewBlocks.Take(12).ToList();
            blockInfo.Text = host == null
                ? "全局最近记录 " + blocks.Count + " 条（下面显示前 12 条）。"
                : "当前站点匹配 " + items.Count + " 条；全局最近共 " + blocks.Count + " 条。";
            if (items.Count == 0)
            {
                blockHost.Children.Add(new TextBlock { Text = "暂无拦截记录。", Opacity = 0.65 });
                return;
            }
            foreach (var b in items)
            {
                blockHost.Children.Add(new TextBlock
                {
                    Text = "[" + b.Kind + "] " + b.Host + "  ·  " + b.At.ToString("MM-dd HH:mm:ss"),
                    FontSize = 12,
                    Opacity = 0.85,
                    TextWrapping = TextWrapping.Wrap
                });
            }
        }
        RenderBlocks();

        var clearBlocks = new Button { Content = "清空拦截记录" };
        clearBlocks.Click += (_, _) =>
        {
            AdBlocker.ClearRecent();
            RenderBlocks();
            Status.Text = "已清空拦截记录。";
        };
        panel.Children.Add(clearBlocks);

        panel.Children.Add(MakePrivacyHeader("自定义拦截规则（Adblock 语法子集）"));
        panel.Children.Add(new TextBlock
        {
            Text = "每行一条，支持：||域名^ 拦截该域及子域；@@||域名^ 例外放行；域名##选择器 隐藏页面元素（##选择器 为全局隐藏）；域名#@#选择器 取消隐藏；! 或 [ 开头为注释。规则只来自你的本地文件或手动导入，不会自动订阅任何远程列表。",
            Opacity = 0.8,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12
        });
        var rulesBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 150,
            MaxHeight = 280,
            PlaceholderText = "例如：\n||ads.example.com^\n@@||tracker.example.com^\nexample.com##.ad-banner\n! 这是注释",
            Text = AdBlocker.GetRulesRaw()
        };
        ScrollViewer.SetVerticalScrollBarVisibility(rulesBox, ScrollBarVisibility.Auto);
        panel.Children.Add(rulesBox);

        var ruleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var saveRules = new Button { Content = "保存并应用" };
        saveRules.Click += async (_, _) =>
        {
            try
            {
                int n = AdBlocker.UpdateRules(rulesBox.Text);
                if (core != null) { try { await core.ExecuteScriptAsync(AdBlocker.BuildHidingBootstrap()); } catch { } }
                Status.Text = "已保存并应用自定义规则（有效网络 / 隐藏规则约 " + n + " 条）。";
            }
            catch (Exception ex) { Status.Text = "保存规则失败：" + ex.Message; }
        };
        var importRules = new Button { Content = "从文件导入…" };
        importRules.Click += async (_, _) =>
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.FileTypeFilter.Add(".txt");
                picker.FileTypeFilter.Add(".list");
                picker.FileTypeFilter.Add("*");
                try { WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this)); } catch { }
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                string text = await Windows.Storage.FileIO.ReadTextAsync(file);
                rulesBox.Text = text ?? "";
                int n = AdBlocker.UpdateRules(rulesBox.Text);
                if (core != null) { try { await core.ExecuteScriptAsync(AdBlocker.BuildHidingBootstrap()); } catch { } }
                Status.Text = "已从 " + file.Name + " 导入并应用规则（约 " + n + " 条）。";
            }
            catch (Exception ex) { Status.Text = "导入规则失败：" + ex.Message; }
        };
        var pickElement = new Button { Content = "选择页面元素屏蔽" };
        pickElement.IsEnabled = core != null && host != null;
        pickElement.Click += (_, _) =>
        {
            if (core == null || host == null) return;
            dialog.Hide();
            RunAfterDialogCloses(() =>
            {
                _ = core.ExecuteScriptAsync(AdBlocker.BuildPickerScript());
                Status.Text = "元素选择模式：悬停并点击要屏蔽的元素；按 Esc 取消。";
            });
        };
        ruleButtons.Children.Add(saveRules);
        ruleButtons.Children.Add(importRules);
        ruleButtons.Children.Add(pickElement);
        panel.Children.Add(ruleButtons);

        panel.Children.Add(MakePrivacyHeader("更多工具"));
        var moreButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var fullClear = new Button { Content = "完整清除浏览数据…" };
        fullClear.Click += (_, _) => { dialog.Hide(); RunAfterDialogCloses(() => _ = ShowClearBrowsingDialog()); };
        var report = new Button { Content = "防护报告" };
        report.Click += (_, _) => { dialog.Hide(); RunAfterDialogCloses(() => { try { ShowProtectionReport(); } catch { } }); };
        var settingsBtn = new Button { Content = "浏览器设置" };
        settingsBtn.Click += (_, _) => { dialog.Hide(); RunAfterDialogCloses(() => { try { ShowSettings(); } catch { } }); };
        moreButtons.Children.Add(fullClear);
        moreButtons.Children.Add(report);
        moreButtons.Children.Add(settingsBtn);
        panel.Children.Add(moreButtons);

        var scroll = new ScrollViewer { Content = panel, MaxHeight = 640 };
        dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "隐私与站点数据",
            Content = scroll,
            CloseButtonText = "关闭"
        };
        await dialog.ShowAsync();
    }

    // ================= 划词翻译 + 朗读（复用多接口 AI） =================
    private async Task TranslateSelectionAsync()
    {
        CoreWebView2 core = null;
        try
        {
            var selectedItem = Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem;
            var tab = browserTabs.FirstOrDefault(t => t.Item == selectedItem);
            core = tab?.View?.CoreWebView2;
        }
        catch { }
        if (core == null)
        {
            await ShowMessageAsync("划词翻译", "没有可用的网页。");
            return;
        }

        string selected = "";
        try
        {
            var json = await core.ExecuteScriptAsync(
                "(function(){ try { return window.getSelection ? window.getSelection().toString() : ''; } catch(e){ return ''; } })()");
            selected = (JsonSerializer.Deserialize<string>(json) ?? "").Trim();
        }
        catch (Exception ex)
        {
            Status.Text = "读取划词失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(selected))
        {
            await ShowMessageAsync("划词翻译", "请先在网页上选中要翻译的文字，再使用此功能。");
            return;
        }

        await TranslateTextAsync(selected, core, "划词翻译");
    }

    /// <summary>对给定文本调用已配置的 AI 翻译，并展示译文与朗读/复制；划词翻译与 OCR 翻译共用。未配置 AI 时仅提示，不发起任何请求。</summary>
    private async Task TranslateTextAsync(string text, CoreWebView2 ttsCore, string title = "划词翻译")
    {
        text = (text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            await ShowMessageAsync(title, "没有可翻译的文本。");
            return;
        }

        if (!AiIsConfigured)
        {
            await ShowMessageAsync(title, "尚未配置可用的 AI 接口。请在“设置 → AI 侧边助手 / 接口设置”中添加接口地址、密钥与模型；仅在你启用并填写完整后才会发起请求。");
            return;
        }

        var prov = AiDefaultProvider();
        if (prov == null)
        {
            await ShowMessageAsync(title, "没有可用的接口，请先在 AI 设置中添加并选择一个接口。");
            return;
        }
        string model = prov.Models?.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? "";
        if (string.IsNullOrWhiteSpace(model))
        {
            await ShowMessageAsync(title, "该接口还没有填写模型名称。");
            return;
        }

        var messages = new List<AiMsg>
        {
            new AiMsg { Role = "system", Content = "你是专业翻译。把用户给出的文本翻译为简体中文；若原文主要是中文，则翻译为英文。只输出译文本身，不要解释、不要加引号或前缀，保持原意与语气。" },
            new AiMsg { Role = "user", Content = text }
        };

        string reply;
        try
        {
            reply = await CallAiAsync(prov, model, messages);
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("翻译失败", ex.Message);
            return;
        }
        if (string.IsNullOrWhiteSpace(reply)) reply = "（接口返回为空）";

        var origBlock = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = 0.75, MaxHeight = 140 };
        var transBlock = new TextBlock { Text = reply, TextWrapping = TextWrapping.Wrap, FontSize = 15 };
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(MakePrivacyHeader("原文"));
        content.Children.Add(origBlock);
        content.Children.Add(MakePrivacyHeader("译文"));
        content.Children.Add(transBlock);
        var scroll = new ScrollViewer { Content = content, MaxHeight = 460 };

        var speakOrig = new Button { Content = "朗读原文" };
        speakOrig.Click += async (_, _) => await SpeakTextAsync(ttsCore, text, IsMostlyChinese(text) ? "zh-CN" : "en-US");
        var speakTrans = new Button { Content = "朗读译文" };
        speakTrans.Click += async (_, _) => await SpeakTextAsync(ttsCore, reply, IsMostlyChinese(reply) ? "zh-CN" : "en-US");
        var copyBtn = new Button { Content = "复制译文" };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(reply);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
                Status.Text = "译文已复制。";
            }
            catch (Exception ex) { Status.Text = "复制失败：" + ex.Message; }
        };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        btns.Children.Add(speakOrig);
        btns.Children.Add(speakTrans);
        btns.Children.Add(copyBtn);

        var root = new StackPanel { Spacing = 10 };
        root.Children.Add(scroll);
        root.Children.Add(btns);

        await new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = title,
            Content = root,
            CloseButtonText = "关闭"
        }.ShowAsync();
    }

    private static bool IsMostlyChinese(string text)
    {
        if (string.IsNullOrEmpty(text)) return true;
        int cjk = 0, letters = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')) letters++;
        }
        return cjk >= letters;
    }

    private async Task SpeakTextAsync(CoreWebView2 core, string text, string lang)
    {
        if (core == null || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            string jsText = JsonSerializer.Serialize(text);
            string langOpt = string.IsNullOrWhiteSpace(lang) ? "" : "u.lang=" + JsonSerializer.Serialize(lang) + ";";
            string script = "(function(){ try { speechSynthesis.cancel(); var u=new SpeechSynthesisUtterance(" + jsText + "); " + langOpt + " speechSynthesis.speak(u); } catch(e){} })()";
            await core.ExecuteScriptAsync(script);
        }
        catch (Exception ex) { Status.Text = "朗读失败：" + ex.Message; }
    }

    private Button fullscreenExitButton;
    private bool isWebFullscreen;
    private bool browserFullscreenActive;
    private BrowserTab fullscreenTab;

    private void ToggleBrowserFullscreen()
    {
        try
        {
            if (browserFullscreenActive) ExitWebFullscreen();
            else EnterBrowserFullscreen(null);
        }
        catch (Exception ex) { Status.Text = "全屏失败：" + ex.Message; }
    }

    private void EnterBrowserFullscreen(BrowserTab tab)
    {
        if (browserFullscreenActive) return;
        browserFullscreenActive = true;
        isWebFullscreen = tab != null;
        fullscreenTab = tab;
        // 隐藏标题栏、标签栏、地址/工具栏和书签栏，使 WebView2 铺满整个窗口，
        // 视频全屏占据整个页面而不是局限在网页框内。
        if (AppTitleBar != null) AppTitleBar.Visibility = Visibility.Collapsed;
        if (Tabs != null) Tabs.Visibility = Visibility.Collapsed;
        if (ToolbarPanel != null) ToolbarPanel.Visibility = Visibility.Collapsed;
        if (FindBar != null) FindBar.Visibility = Visibility.Collapsed;
        if (SuggestLayer != null) SetSuggestLayerVisibility(Visibility.Collapsed);
        EnsureFullscreenExitButton();
        if (fullscreenExitButton != null) fullscreenExitButton.Visibility = Visibility.Visible;
        AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen);
    }

    private void OnContainsFullScreenElementChanged(BrowserTab tab, CoreWebView2 core)
    {
        try
        {
            if (core.ContainsFullScreenElement) EnterBrowserFullscreen(tab);
            else if (isWebFullscreen && (fullscreenTab == null || fullscreenTab == tab)) ExitWebFullscreen();
        }
        catch (Exception ex) { Status.Text = "全屏状态更新失败：" + ex.Message; }
    }

    private void EnsureFullscreenExitButton()
    {
        if (fullscreenExitButton != null) return;
        try
        {
            fullscreenExitButton = new Button
            {
                Content = "退出全屏 (Esc)",
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(200, 0, 0, 0)),
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(10, 6, 10, 6),
                CornerRadius = new CornerRadius(6),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 12, 12, 0),
                Visibility = Visibility.Collapsed
            };
            fullscreenExitButton.Click += (_, _) => ExitWebFullscreen();
            Grid.SetRow(fullscreenExitButton, 3);
            RootGrid.Children.Add(fullscreenExitButton);
            RootGrid.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Escape && browserFullscreenActive) { e.Handled = true; ExitWebFullscreen(); } };
        }
        catch { }
    }

    private void ExitWebFullscreen()
    {
        if (!browserFullscreenActive) return;
        try
        {
            var target = fullscreenTab;
            browserFullscreenActive = false;
            isWebFullscreen = false;
            fullscreenTab = null;
            if (AppTitleBar != null) AppTitleBar.Visibility = Visibility.Visible;
            if (Tabs != null) Tabs.Visibility = preferences.ShowTabs ? Visibility.Visible : Visibility.Collapsed;
            if (ToolbarPanel != null) ToolbarPanel.Visibility = Visibility.Visible;
            if (FindBar != null) FindBar.Visibility = Visibility.Collapsed;
            if (SuggestLayer != null) SetSuggestLayerVisibility(Visibility.Collapsed);
            if (fullscreenExitButton != null) fullscreenExitButton.Visibility = Visibility.Collapsed;
            // 通知发起全屏的标签退出网页元素全屏
            var core = target?.View?.CoreWebView2 ?? Browser?.CoreWebView2;
            if (core != null) _ = core.ExecuteScriptAsync("if (document.fullscreenElement && document.exitFullscreen) document.exitFullscreen();");
            AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
        }
        catch { }
    }

    private void ToggleMuteCurrentTab()
    {
        try
        {
            var core = Browser?.CoreWebView2;
            if (core == null) return;
            core.IsMuted = !core.IsMuted;
            Status.Text = core.IsMuted ? "当前标签已静音。" : "已取消静音。";
            UpdateTabMediaIndicators();
        }
        catch (Exception ex) { Status.Text = "静音切换失败：" + ex.Message; }
    }

    // 在标签头显示静音 / 画中画状态指示（通过 Header 图标前缀）。
    private void UpdateTabMediaIndicators()
    {
        try
        {
            foreach (var tab in browserTabs)
            {
                var core = tab.View?.CoreWebView2;
                bool muted = core != null && core.IsMuted;
                string baseTitle = tab.Title ?? "新标签页";
                string prefix = muted ? "🔇 " : "";
                tab.Item.Header = prefix + baseTitle;
            }
        }
        catch { }
    }

    private async void PictureInPicture_Click(object sender, RoutedEventArgs e)
    {
        var core = Browser?.CoreWebView2;
        if (core == null) return;
        try
        {
            string result = await core.ExecuteScriptAsync("(function(){var v=document.querySelector('video');if(!v)return 'no-video';if(document.pictureInPictureElement){document.exitPictureInPicture();return 'off';}if(v.requestPictureInPicture){v.requestPictureInPicture();return 'on';}return 'unsupported';})();");
            if (result == "\"no-video\"") Status.Text = "当前页面没有可画中画的视频。";
        }
        catch (Exception ex) { Status.Text = "画中画失败：" + ex.Message; }
    }

    private Grid historyLayer;
    private Border historyDrawer;
    private TextBox historyFilterBox;
    private ComboBox historySiteFilter;
    private StackPanel historyListHost;

    private static string HistoryHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https") ? uri.Host : "";

    private async Task DeleteHistoryItemAsync(HistoryItem item)
    {
        if (item == null) return;
        history.Remove(item);
        await SaveListAsync("history.json", history);
    }

    private void RefreshHistorySiteFilter()
    {
        if (historySiteFilter == null) return;
        string current = historySiteFilter.SelectedItem as string;
        var hosts = history.Select(h => HistoryHost(h.Url)).Where(h => h.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).Take(60).ToList();
        historySiteFilter.Items.Clear();
        historySiteFilter.Items.Add("全部站点");
        foreach (var h in hosts) historySiteFilter.Items.Add(h);
        historySiteFilter.SelectedItem = hosts.Contains(current ?? "", StringComparer.OrdinalIgnoreCase) ? current : "全部站点";
    }

    private void ShowHistorySidebar()
    {
        try
        {
            if (historyLayer == null) EnsureHistoryLayer();
            bool show = historyLayer.Visibility != Visibility.Visible;
            if (!show) { CloseHistorySidebar(); return; }
            ResetSidebarCloseState();
            CloseOtherSidebars(SidebarKind.History);
            EnsureSharedSidebarDim();
            historyLayer.Visibility = Visibility.Visible;
            sharedSidebarDim.Visibility = Visibility.Visible;
            activeSidebar = SidebarKind.History;
            AnimateSidebar(historyDrawerTransform, 360, 0);
            UpdateCefHostBounds();
            RefreshHistorySiteFilter();
            RenderHistorySidebar();
        }
        catch (Exception ex) { Status.Text = "打开历史记录侧边栏失败：" + ex.Message; }
    }

    private void CloseHistorySidebar()
    {
        if (historyLayer == null || historyLayer.Visibility != Visibility.Visible) return;
        BeginSidebarClose();
        if (activeSidebar == SidebarKind.History) activeSidebar = SidebarKind.None;
        UpdateCefHostBounds();
        AnimateSidebar(historyDrawerTransform, historyDrawerTransform?.X ?? 0, 360, () =>
        {
            try
            {
                historyLayer.Visibility = Visibility.Collapsed;
                if (sharedSidebarDim != null) sharedSidebarDim.Visibility = Visibility.Collapsed;
            }
            catch { }
            EndSidebarClose();
        });
    }

    private void EnsureHistoryLayer()
    {
        historyListHost = new StackPanel { Spacing = 2, Padding = new Thickness(4) };
        var scroll = new ScrollViewer { Content = historyListHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        historyFilterBox = new TextBox { PlaceholderText = "搜索历史…", Margin = new Thickness(10, 0, 10, 6) };
        historyFilterBox.TextChanged += (_, _) => RenderHistorySidebar();

        var header = new Grid { Padding = new Thickness(12, 10, 8, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = "历史记录", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 0);
        var closeBtn = new Button { Content = "\uE711", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 8, 6), VerticalAlignment = VerticalAlignment.Center };
        closeBtn.Click += (_, _) => CloseHistorySidebar();
        ToolTipService.SetToolTip(closeBtn, "关闭");
        var openFullBtn = new Button { Content = "\uE8A7", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), Padding = new Thickness(8, 6, 8, 6), VerticalAlignment = VerticalAlignment.Center };
        openFullBtn.Click += (_, _) => { CloseHistorySidebar(); OpenHistoryInNewTab(); };
        ToolTipService.SetToolTip(openFullBtn, "在新标签页打开完整历史");
        var headerBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        headerBtns.Children.Add(openFullBtn);
        headerBtns.Children.Add(closeBtn);
        Grid.SetColumn(headerBtns, 1);
        header.Children.Add(title);
        header.Children.Add(headerBtns);

        historySiteFilter = new ComboBox { Margin = new Thickness(10, 0, 10, 6), HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "按站点筛选" };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(historySiteFilter, "按站点筛选历史");
        historySiteFilter.SelectionChanged += (_, _) => RenderHistorySidebar();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(header);
        root.Children.Add(historyFilterBox);
        Grid.SetRow(historyFilterBox, 1);
        root.Children.Add(historySiteFilter);
        Grid.SetRow(historySiteFilter, 2);
        root.Children.Add(scroll);
        Grid.SetRow(scroll, 3);

        historyDrawerTransform = new TranslateTransform { X = 360 };
        historyDrawer = new Border
        {
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = DrawerBackgroundBrush(),
            BorderBrush = DrawerBorderBrush(),
            BorderThickness = new Thickness(1, 0, 0, 0),
            RenderTransform = historyDrawerTransform,
            Child = WrapGlassContent(root, drawer: true)
        };
        historyLayer = new Grid { Background = null, Visibility = Visibility.Collapsed };
        Grid.SetRow(historyLayer, 3);
        historyLayer.Children.Add(historyDrawer);
        RootGrid.Children.Add(historyLayer);
    }

    private void RenderHistorySidebar()
    {
        if (historyListHost == null) return;
        historyListHost.Children.Clear();
        string q = historyFilterBox?.Text ?? "";
        string site = historySiteFilter?.SelectedItem as string;
        if (string.IsNullOrEmpty(site) || site == "全部站点") site = "";
        var items = history.Where(h =>
                (string.IsNullOrWhiteSpace(q) || (h.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (h.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                && (site.Length == 0 || string.Equals(HistoryHost(h.Url), site, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(h => h.Visited).Take(120).ToList();
        if (items.Count == 0) { historyListHost.Children.Add(new TextBlock { Text = "没有历史记录。", Opacity = 0.7, Margin = new Thickness(8) }); return; }
        DateTime lastDay = DateTime.MinValue;
        foreach (var h in items)
        {
            if (h.Visited.Date != lastDay)
            {
                lastDay = h.Visited.Date;
                historyListHost.Children.Add(new TextBlock { Text = lastDay.ToString("yyyy年MM月dd日 ddd"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(6, 8, 0, 4) });
            }
            var row = new Grid { ColumnSpacing = 4 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var btn = new Button { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(6, 4, 6, 4) };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            sp.Children.Add(new TextBlock { Text = h.Visited.ToString("HH:mm"), Width = 40, Opacity = 0.7, FontSize = 12 });
            sp.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(h.Title) ? h.Url : h.Title, Width = 220, TextTrimming = TextTrimming.CharacterEllipsis });
            btn.Content = sp;
            string url = h.Url;
            btn.Click += (_, _) => { CreateTab(url); CloseHistorySidebar(); };
            Grid.SetColumn(btn, 0); row.Children.Add(btn);
            var del = new Button { Content = "\uE74D", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 11, Padding = new Thickness(4, 2, 4, 2), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(del, "删除历史记录：" + (h.Title ?? h.Url));
            var entry = h;
            del.Click += async (_, _) => { await DeleteHistoryItemAsync(entry); RefreshHistorySiteFilter(); RenderHistorySidebar(); };
            Grid.SetColumn(del, 1); row.Children.Add(del);
            historyListHost.Children.Add(row);
        }
    }

    private void OpenHistoryInNewTab()
    {
        CreateTab("about:blank");
        // 新标签页打开完整历史：在切换到该标签后把 PageArea 覆盖为历史页，返回时恢复 WebView。
        DispatcherQueue.TryEnqueue(async () =>
        {
            await Task.Delay(150);
            ShowHistoryPage();
        });
    }

    // ================= 完整历史记录页 =================
    private void ShowHistoryPage()
    {
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Stretch };
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var filter = new TextBox { PlaceholderText = "搜索历史记录…", Width = 260 };
        var site = new ComboBox { PlaceholderText = "全部站点", Width = 180 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(site, "按站点筛选历史");
        site.Items.Add("全部站点");
        foreach (var host in history.Select(h => HistoryHost(h.Url)).Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(h => h, StringComparer.OrdinalIgnoreCase).Take(100)) site.Items.Add(host);
        site.SelectedIndex = 0;
        var range = new ComboBox { ItemsSource = new[] { "全部时间", "今天", "最近 7 天", "最近 30 天" }, SelectedIndex = 0, Width = 120 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(range, "按时间范围筛选历史");
        var clearFiltered = new Button { Content = "清除筛选结果" };
        var close = new Button { Content = "返回浏览" };
        close.Click += (_, _) => ShowActiveTab();
        var clear = new Button { Content = "清除全部历史" };
        top.Children.Add(filter); top.Children.Add(site); top.Children.Add(range); top.Children.Add(clearFiltered); top.Children.Add(clear); top.Children.Add(close);
        var listHost = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer { Content = listHost, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(top); panel.Children.Add(scroll);

        List<HistoryItem> FilteredItems()
        {
            string q = filter.Text ?? "";
            string host = site.SelectedItem as string;
            if (string.IsNullOrEmpty(host) || host == "全部站点") host = "";
            DateTime cutoff = range.SelectedIndex switch { 1 => DateTime.Today, 2 => DateTime.Now.AddDays(-7), 3 => DateTime.Now.AddDays(-30), _ => DateTime.MinValue };
            return history.Where(h =>
                    (string.IsNullOrWhiteSpace(q) || (h.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (h.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                    && (host.Length == 0 || string.Equals(HistoryHost(h.Url), host, StringComparison.OrdinalIgnoreCase))
                    && h.Visited >= cutoff)
                .OrderByDescending(h => h.Visited).ToList();
        }

        void Render()
        {
            listHost.Children.Clear();
            var items = FilteredItems();
            if (items.Count == 0) { listHost.Children.Add(new TextBlock { Text = "没有历史记录。", Opacity = 0.7 }); return; }
            DateTime lastDay = DateTime.MinValue;
            foreach (var h in items.Take(500))
            {
                if (h.Visited.Date != lastDay)
                {
                    lastDay = h.Visited.Date;
                    listHost.Children.Add(new TextBlock { Text = lastDay.ToString("yyyy年MM月dd日 ddd"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
                }
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var btn = new Button { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                sp.Children.Add(new TextBlock { Text = h.Visited.ToString("HH:mm"), Width = 52, Opacity = 0.7, FontSize = 12 });
                sp.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(h.Title) ? h.Url : h.Title, Width = 320, TextTrimming = TextTrimming.CharacterEllipsis });
                sp.Children.Add(new TextBlock { Text = h.Url, Opacity = 0.6, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                btn.Content = sp;
                string url = h.Url;
                btn.Click += (_, _) => { CreateTab(url); ShowActiveTab(); };
                Grid.SetColumn(btn, 0); row.Children.Add(btn);
                var del = new Button { Content = "\uE74D", FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 12, Padding = new Thickness(6, 2, 6, 2), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(del, "删除历史记录：" + (h.Title ?? h.Url));
                var entry = h;
                del.Click += async (_, _) => { await DeleteHistoryItemAsync(entry); Render(); };
                Grid.SetColumn(del, 1); row.Children.Add(del);
                listHost.Children.Add(row);
            }
            if (items.Count > 500) listHost.Children.Add(new TextBlock { Text = "仅显示最近 500 条（共 " + items.Count + " 条匹配），可用筛选缩小范围。", Opacity = 0.6, FontSize = 12, Margin = new Thickness(0, 8, 0, 0) });
        }
        filter.TextChanged += (_, _) => Render();
        site.SelectionChanged += (_, _) => Render();
        range.SelectionChanged += (_, _) => Render();
        clearFiltered.Click += async (_, _) =>
        {
            var targets = FilteredItems();
            if (targets.Count == 0) { Status.Text = "当前筛选条件下没有可清除的历史记录。"; return; }
            var confirm = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "清除筛选结果", Content = "确定删除当前筛选出的 " + targets.Count + " 条历史记录吗？", PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            foreach (var item in targets) history.Remove(item);
            await SaveListAsync("history.json", history);
            Render();
            Status.Text = "已删除 " + targets.Count + " 条历史记录。";
        };
        clear.Click += async (_, _) =>
        {
            var confirm = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "清除全部历史", Content = "确定清除全部 " + history.Count + " 条历史记录吗？", PrimaryButtonText = "清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
            history.Clear(); await SaveListAsync("history.json", history); Render(); Status.Text = "历史记录已清除。";
        };
        Render();

        ShowCefView(null);
        PageArea.Children.Clear();
        PageArea.Children.Add(panel);
    }

    // ================= 设置：浏览增强区 =================
    private void BuildExtraSettings(StackPanel panel, ContentDialog owner)
    {
        var findBar = new ToggleSwitch { Header = "启用页面内悬浮查找条（关闭后使用弹窗查找）", IsOn = preferences.FindBarEnabled };
        findBar.Toggled += async (_, _) => { preferences.FindBarEnabled = findBar.IsOn; if (!findBar.IsOn) HideFindBar(); await SavePreferencesAsync(); };

        var httpsUp = new ToggleSwitch { Header = "HTTPS 升级（优先使用加密连接）", IsOn = preferences.HttpsUpgrade };
        httpsUp.Toggled += async (_, _) => { preferences.HttpsUpgrade = httpsUp.IsOn; await SavePreferencesAsync(); ShowToast("HTTPS 升级已" + (httpsUp.IsOn ? "开启" : "关闭") + "，新导航立即生效。"); };

        var dns = new ToggleSwitch { Header = "安全 DNS（DoH，加密域名解析）", IsOn = preferences.SecureDns };
        var dnsTemplate = new TextBox { Header = "DoH 模板地址", Text = preferences.DnsTemplate };
        dns.Toggled += async (_, _) => { preferences.SecureDns = dns.IsOn; await SavePreferencesAsync(); ShowToast("安全 DNS 设置已保存，重启浏览器后生效。"); };
        dnsTemplate.TextChanged += async (_, _) => { preferences.DnsTemplate = dnsTemplate.Text; await SavePreferencesAsync(); };

        var dark = new ToggleSwitch { Header = "强制所有网页使用深色", IsOn = preferences.ForceDark };
        var darkMode = new ComboBox { Header = "深色生效时间", ItemsSource = new[] { "始终", "按时间段" }, SelectedIndex = preferences.ForceDarkMode == "schedule" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var darkStart = new TextBox { Header = "开始时间 (HH:mm)", Text = preferences.ForceDarkStart };
        var darkEnd = new TextBox { Header = "结束时间 (HH:mm)", Text = preferences.ForceDarkEnd };
        dark.Toggled += async (_, _) => { preferences.ForceDark = dark.IsOn; await SavePreferencesAsync(); ApplyPageEnhancementsToAllTabs(); };
        darkMode.SelectionChanged += async (_, _) => { preferences.ForceDarkMode = darkMode.SelectedIndex == 1 ? "schedule" : "always"; await SavePreferencesAsync(); ApplyPageEnhancementsToAllTabs(); };
        darkStart.TextChanged += async (_, _) => { preferences.ForceDarkStart = darkStart.Text; await SavePreferencesAsync(); };
        darkEnd.TextChanged += async (_, _) => { preferences.ForceDarkEnd = darkEnd.Text; await SavePreferencesAsync(); };

        var globalUserScripts = new ToggleSwitch { Header = "允许全局用户脚本（默认开启）", IsOn = preferences.AllowGlobalUserScripts };
        globalUserScripts.Toggled += async (_, _) =>
        {
            preferences.AllowGlobalUserScripts = globalUserScripts.IsOn;
            await SavePreferencesAsync();
            await RegisterUserscriptsAsync(Browser?.CoreWebView2);
        };

        var perSiteZoom = new ToggleSwitch { Header = "按网站记住缩放比例", IsOn = preferences.PerSiteZoom };
        perSiteZoom.Toggled += async (_, _) => { preferences.PerSiteZoom = perSiteZoom.IsOn; await SavePreferencesAsync(); };

        var importConfig = new Button { Content = "导入配置…" };
        importConfig.Click += (_, _) => { owner?.Hide(); RunAfterDialogCloses(() => _ = ImportConfigurationAsync()); };

        var hint = new TextBlock { Text = "HTTPS 升级、安全 DNS、启动深色等为浏览器启动参数，修改后重启浏览器完全生效；网页深色与缩放会即时应用。", FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };

        panel.Children.Add(new TextBlock { Text = "浏览增强与配置导入", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(findBar);
        panel.Children.Add(httpsUp);
        panel.Children.Add(dns); panel.Children.Add(dnsTemplate);
        panel.Children.Add(dark); panel.Children.Add(darkMode); panel.Children.Add(darkStart); panel.Children.Add(darkEnd);
        panel.Children.Add(globalUserScripts);
        panel.Children.Add(perSiteZoom);
        panel.Children.Add(importConfig);
        panel.Children.Add(hint);
    }

    // ================= 密码管理器：CSV 导入（Edge / Chrome） =================
    private async Task<string> ImportPasswordCsvAsync()
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".csv");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file == null) return "已取消导入。";

            string text = await File.ReadAllTextAsync(file.Path);
            var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return "CSV 文件为空。";

            var header = ParseCsvLine(lines[0]).ConvertAll(h => h.Trim().Trim('"').ToLowerInvariant());
            int idxUrl = header.FindIndex(h => h is "url" or "login_uri" or "网址" or "网站");
            int idxUser = header.FindIndex(h => h is "username" or "login_username" or "账号" or "用户名");
            int idxPass = header.FindIndex(h => h is "password" or "login_password" or "密码");
            int startRow;
            if (idxUrl >= 0 && idxPass >= 0)
            {
                startRow = 1;
            }
            else
            {
                // 无标准表头：按 Edge/Chrome 导出列序 name,url,username,password 处理；若首行像表头则跳过
                idxUrl = 1; idxUser = 2; idxPass = 3;
                startRow = lines[0].Contains("http", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            }

            int count = 0, skipped = 0;
            for (int i = startRow; i < lines.Length; i++)
            {
                var fields = ParseCsvLine(lines[i]);
                int maxNeeded = Math.Max(idxUrl, idxPass);
                if (fields.Count <= maxNeeded) { skipped++; continue; }
                string url = idxUrl >= 0 && idxUrl < fields.Count ? fields[idxUrl].Trim() : "";
                string user = idxUser >= 0 && idxUser < fields.Count ? fields[idxUser].Trim() : "";
                string pass = idxPass >= 0 && idxPass < fields.Count ? fields[idxPass] : "";
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrEmpty(pass)) { skipped++; continue; }

                string host = url.Trim();
                if (Uri.TryCreate(host, UriKind.Absolute, out var parsed)) host = parsed.Host;
                else
                {
                    int slash = host.IndexOf('/');
                    if (slash >= 0) host = host[..slash];
                }
                host = host.Trim();
                if (string.IsNullOrWhiteSpace(host)) { skipped++; continue; }

                PasswordVault.AddOrUpdate(new VaultEntry { Site = host, Username = user, Password = pass });
                count++;
            }
            return "导入完成：成功 " + count + " 条" + (skipped > 0 ? "，跳过 " + skipped + " 行（缺少网址或密码）" : "") + "。";
        }
        catch (Exception ex) { return "CSV 导入失败：" + ex.Message; }
    }

    private static List<string> ParseCsvLine(string line)
    {
        var result = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { result.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        result.Add(sb.ToString());
        return result;
    }
}
