using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using System.Net.Http;
using System.Text.Json;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Edge18.Desktop;

public sealed partial class MainWindow
{
    private bool suppressSuggest;
    private static readonly HttpClient SuggestHttp = new() { Timeout = TimeSpan.FromSeconds(3) };
    private const string NewTabHost = "cg.newtab";

    private sealed class SuggestOption
    {
        public string Display { get; set; }
        public string Value { get; set; }
        public override string ToString() => Display;
    }

    // ================= 地址栏智能建议 =================
    private async void Address_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (suppressSuggest) return;
        await RefreshSuggestionsAsync();
    }

    private async Task DelayedHideSuggestionsAsync()
    {
        await Task.Delay(200);
        try { SuggestLayer.Visibility = Visibility.Collapsed; } catch { }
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
            if (input.Length == 0 || !addressEditing) { SuggestLayer.Visibility = Visibility.Collapsed; return; }
            var options = new List<SuggestOption>();
            bool IsUrlLike = Uri.TryCreate(input, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
                || (!input.Contains(' ') && input.Contains('.'));

            foreach (var b in bookmarks.Where(x => (x.Title ?? "").Contains(input, StringComparison.OrdinalIgnoreCase) || (x.Url ?? "").Contains(input, StringComparison.OrdinalIgnoreCase)).Take(5))
                options.Add(new SuggestOption { Display = "★ " + b.Title, Value = b.Url });
            foreach (var h in history.Where(x => (x.Title ?? "").Contains(input, StringComparison.OrdinalIgnoreCase) || (x.Url ?? "").Contains(input, StringComparison.OrdinalIgnoreCase)).Take(5))
                options.Add(new SuggestOption { Display = "↻ " + h.Title, Value = h.Url });
            foreach (var q in searchQueries.Where(x => x.Contains(input, StringComparison.OrdinalIgnoreCase)).Take(4))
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

            if (options.Count == 0) { SuggestLayer.Visibility = Visibility.Collapsed; return; }
            SuggestList.ItemsSource = options;
            SuggestList.DisplayMemberPath = "Display";
            PositionSuggestLayer();
            SuggestLayer.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private void Suggest_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SuggestOption opt) return;
        SuggestLayer.Visibility = Visibility.Collapsed;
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
            string index = Path.Combine(dir, "index.html");
            File.WriteAllText(index, BuildNewTabHtml());
            core.SetVirtualHostNameToFolderMapping(NewTabHost, dir, CoreWebView2HostResourceAccessKind.Allow);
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
        foreach (var s in sites)
        {
            string title = string.IsNullOrWhiteSpace(s.title) ? s.host : s.title;
            cards.Append("<a class=\"card\" href=\"").Append(System.Net.WebUtility.HtmlEncode(s.url)).Append("\">")
                 .Append("<div class=\"fav\">").Append(System.Net.WebUtility.HtmlEncode(s.host.Length > 0 ? s.host[..1].ToUpper() : "?")).Append("</div>")
                 .Append("<div class=\"t\">").Append(System.Net.WebUtility.HtmlEncode(title.Length > 24 ? title[..24] + "…" : title)).Append("</div>")
                 .Append("<div class=\"h\">").Append(System.Net.WebUtility.HtmlEncode(s.host)).Append("</div></a>");
        }
        if (cards.Length == 0)
            cards.Append("<div class=\"empty\">浏览一些网站后，这里会显示常用站点。</div>");
        return "<!doctype html><html lang=\"zh\"><head><meta charset=\"utf-8\"><title>新标签页 · 晁光</title><style>" +
            "body{margin:0;font-family:'Segoe UI','Microsoft YaHei',sans-serif;background:linear-gradient(135deg,#0f2027,#203a43,#2c5364);color:#fff;min-height:100vh;}" +
            ".wrap{max-width:900px;margin:0 auto;padding:70px 24px;}h1{font-weight:600;letter-spacing:1px;margin-bottom:28px;}" +
            "form{display:flex;background:rgba(255,255,255,.12);border-radius:12px;padding:6px;backdrop-filter:blur(8px);}" +
            "input{flex:1;border:0;background:transparent;color:#fff;font-size:16px;padding:12px 14px;outline:none;}input::placeholder{color:rgba(255,255,255,.6);}" +
            "button{border:0;border-radius:8px;padding:0 22px;background:#4a90e2;color:#fff;font-size:15px;cursor:pointer;}" +
            ".grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(150px,1fr));gap:14px;margin-top:40px;}" +
            ".card{display:block;text-decoration:none;color:#fff;background:rgba(255,255,255,.08);border:1px solid rgba(255,255,255,.12);border-radius:14px;padding:16px;transition:.15s;}" +
            ".card:hover{background:rgba(255,255,255,.18);transform:translateY(-2px);}.fav{width:40px;height:40px;border-radius:10px;background:#4a90e2;display:flex;align-items:center;justify-content:center;font-size:20px;font-weight:700;margin-bottom:10px;}" +
            ".t{font-size:14px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}.h{font-size:12px;opacity:.65;margin-top:4px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;}.empty{opacity:.7;grid-column:1/-1;text-align:center;padding:30px;}</style></head><body><div class=\"wrap\">" +
            "<h1>晁光高速浏览器</h1>" +
            "<form action=\"https://www.baidu.com/s\" method=\"get\"><input name=\"wd\" placeholder=\"搜索或输入网址\" autofocus><button type=\"submit\">搜索</button></form>" +
            "<div class=\"grid\">" + cards + "</div></div></body></html>";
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
        if (IsVisualDescendant(src, SiteInfoButton) || IsVisualDescendant(src, Address)) return;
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
 window.__cgReading=true;
 var s=document.createElement('style');s.id='cg-reading';
 s.textContent='html,body{background:#f7f3ea!important;} body>*{visibility:hidden!important;} #__cgread{visibility:visible!important;position:absolute;left:0;top:0;width:100%;max-width:760px;margin:0 auto;padding:44px 26px;background:#f7f3ea;color:#222;line-height:1.85;font-size:18px;box-sizing:border-box;} #__cgread *{visibility:visible!important;background:transparent!important;color:#222!important;} #__cgread img{max-width:100%;}';
 var wrap=document.createElement('div');wrap.id='__cgread';wrap.innerHTML=el.innerHTML;
 document.documentElement.appendChild(s);document.body.appendChild(wrap);window.scrollTo(0,0);
})();";
        try { await core.ExecuteScriptAsync(script); } catch (Exception ex) { Status.Text = "阅读模式失败：" + ex.Message; }
    }

    private async void Screenshot_Click(object sender, RoutedEventArgs e)
    {
        var core = Browser?.CoreWebView2;
        if (core == null) return;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "chaoguang-screenshot" };
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            using var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
            uint size = (uint)stream.Size;
            await reader.LoadAsync(size);
            byte[] bytes = new byte[size];
            reader.ReadBytes(bytes);
            await File.WriteAllBytesAsync(file.Path, bytes);
            Status.Text = "截图已保存：" + file.Path;
        }
        catch (Exception ex) { await ShowMessageAsync("截图失败", ex.Message); }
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
        if (preferences.SecureDns)
        {
            args.Add("--dns-over-https-mode=secure");
            args.Add("--dns-over-https-templates=" + preferences.DnsTemplate);
        }
        if (ForceDarkActiveNow()) args.Add("--force-dark-mode");
        return string.Join(" ", args);
    }

    private async void ApplyPageEnhancements(CoreWebView2 core)
    {
        if (core == null) return;
        try
        {
            string host = "";
            try { host = new Uri(core.Source).Host; } catch { }
            if (preferences.PerSiteZoom && !string.IsNullOrEmpty(host) && preferences.SiteZoom.TryGetValue(host, out double zoom) && zoom > 0)
                await core.ExecuteScriptAsync("document.body.style.zoom='" + zoom.ToString(System.Globalization.CultureInfo.InvariantCulture) + "';");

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

    private void ToggleMuteCurrentTab()
    {
        try
        {
            var core = Browser?.CoreWebView2;
            if (core == null) return;
            core.IsMuted = !core.IsMuted;
            Status.Text = core.IsMuted ? "当前标签已静音。" : "已取消静音。";
        }
        catch (Exception ex) { Status.Text = "静音切换失败：" + ex.Message; }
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

    // ================= 完整历史记录页 =================
    private void ShowHistoryPage()
    {
        var panel = new StackPanel { Spacing = 8, Padding = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Stretch };
        var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var filter = new TextBox { PlaceholderText = "搜索历史记录…", Width = 320 };
        var close = new Button { Content = "返回浏览" };
        close.Click += (_, _) => ShowActiveTab();
        var clear = new Button { Content = "清除全部历史" };
        top.Children.Add(filter); top.Children.Add(clear); top.Children.Add(close);
        var listHost = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer { Content = listHost, MaxHeight = 560, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(top); panel.Children.Add(scroll);

        void Render()
        {
            listHost.Children.Clear();
            string q = filter.Text ?? "";
            var items = history.Where(h => string.IsNullOrWhiteSpace(q) || (h.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (h.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(h => h.Visited).Take(500).ToList();
            if (items.Count == 0) listHost.Children.Add(new TextBlock { Text = "没有历史记录。", Opacity = 0.7 });
            DateTime lastDay = DateTime.MinValue;
            foreach (var h in items)
            {
                if (h.Visited.Date != lastDay)
                {
                    lastDay = h.Visited.Date;
                    listHost.Children.Add(new TextBlock { Text = lastDay.ToString("yyyy年MM月dd日 ddd"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 4) });
                }
                var btn = new Button { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left, HorizontalAlignment = HorizontalAlignment.Stretch };
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                sp.Children.Add(new TextBlock { Text = h.Visited.ToString("HH:mm"), Width = 52, Opacity = 0.7, FontSize = 12 });
                sp.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(h.Title) ? h.Url : h.Title, Width = 320, TextTrimming = TextTrimming.CharacterEllipsis });
                sp.Children.Add(new TextBlock { Text = h.Url, Opacity = 0.6, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
                btn.Content = sp;
                string url = h.Url;
                btn.Click += (_, _) => { CreateTab(url); ShowActiveTab(); };
                listHost.Children.Add(btn);
            }
        }
        filter.TextChanged += (_, _) => Render();
        clear.Click += async (_, _) => { history.Clear(); await SaveListAsync("history.json", history); Render(); Status.Text = "历史记录已清除。"; };
        Render();

        PageArea.Children.Clear();
        PageArea.Children.Add(panel);
    }

    // ================= 设置：浏览增强区 =================
    private void BuildExtraSettings(StackPanel panel, ContentDialog owner)
    {
        var findBar = new ToggleSwitch { Header = "启用页面内悬浮查找条（关闭后使用弹窗查找）", IsOn = preferences.FindBarEnabled };
        findBar.Toggled += async (_, _) => { preferences.FindBarEnabled = findBar.IsOn; if (!findBar.IsOn) HideFindBar(); await SavePreferencesAsync(); };

        var httpsUp = new ToggleSwitch { Header = "HTTPS 升级（优先使用加密连接）", IsOn = preferences.HttpsUpgrade };
        httpsUp.Toggled += async (_, _) => { preferences.HttpsUpgrade = httpsUp.IsOn; await SavePreferencesAsync(); };

        var dns = new ToggleSwitch { Header = "安全 DNS（DoH，加密域名解析）", IsOn = preferences.SecureDns };
        var dnsTemplate = new TextBox { Header = "DoH 模板地址", Text = preferences.DnsTemplate };
        dns.Toggled += async (_, _) => { preferences.SecureDns = dns.IsOn; await SavePreferencesAsync(); };
        dnsTemplate.TextChanged += async (_, _) => { preferences.DnsTemplate = dnsTemplate.Text; await SavePreferencesAsync(); };

        var dark = new ToggleSwitch { Header = "强制所有网页使用深色", IsOn = preferences.ForceDark };
        var darkMode = new ComboBox { Header = "深色生效时间", ItemsSource = new[] { "始终", "按时间段" }, SelectedIndex = preferences.ForceDarkMode == "schedule" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var darkStart = new TextBox { Header = "开始时间 (HH:mm)", Text = preferences.ForceDarkStart };
        var darkEnd = new TextBox { Header = "结束时间 (HH:mm)", Text = preferences.ForceDarkEnd };
        dark.Toggled += async (_, _) => { preferences.ForceDark = dark.IsOn; await SavePreferencesAsync(); ApplyPageEnhancements(Browser?.CoreWebView2); };
        darkMode.SelectionChanged += async (_, _) => { preferences.ForceDarkMode = darkMode.SelectedIndex == 1 ? "schedule" : "always"; await SavePreferencesAsync(); };
        darkStart.TextChanged += async (_, _) => { preferences.ForceDarkStart = darkStart.Text; await SavePreferencesAsync(); };
        darkEnd.TextChanged += async (_, _) => { preferences.ForceDarkEnd = darkEnd.Text; await SavePreferencesAsync(); };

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
