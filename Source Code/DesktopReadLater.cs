using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Text.Json;

namespace Chaoguang.Desktop;

// ===================== 稍后读 + 本地全文知识库 =====================
internal sealed class ReadLaterItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string Content { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTime SavedAt { get; set; }
}

internal static class ReadLaterStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string FilePath => Path.Combine(Dir, "read-later.json");
    private static readonly object Gate = new();

    public static List<ReadLaterItem> Load()
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<ReadLaterItem>();
                var list = JsonSerializer.Deserialize<List<ReadLaterItem>>(File.ReadAllText(FilePath));
                return list ?? new List<ReadLaterItem>();
            }
            catch (Exception ex) { AppLog.Write("READLATER", "读取失败：" + ex.Message); return new List<ReadLaterItem>(); }
        }
    }

    public static void Save(List<ReadLaterItem> items)
    {
        lock (Gate)
        {
            try { Directory.CreateDirectory(Dir); File.WriteAllText(FilePath, JsonSerializer.Serialize(items)); }
            catch (Exception ex) { AppLog.Write("READLATER", "写入失败：" + ex.Message); }
        }
    }

    public static void Upsert(ReadLaterItem item)
    {
        var all = Load();
        all.RemoveAll(x => string.Equals(x.Url, item.Url, StringComparison.OrdinalIgnoreCase));
        all.Insert(0, item);
        if (all.Count > 500) all.RemoveRange(500, all.Count - 500);
        Save(all);
    }

    public static void Remove(string id)
    {
        var all = Load();
        all.RemoveAll(x => x.Id == id);
        Save(all);
    }
}

public sealed partial class MainWindow
{
    // 与阅读模式一致的“最佳正文容器”启发式提取，但返回结构化纯文本用于本地保存/检索。
    private const string ExtractArticleScript = @"(function(){
 try{
  var best=null,bestLen=0;
  document.querySelectorAll('div,section,article,main').forEach(function(d){
    var t=(d.innerText||''); var ps=d.querySelectorAll('p').length;
    var score=t.length+ps*60;
    if(t.length>200 && score>bestLen){ bestLen=score; best=d; }
  });
  var cands=Array.prototype.slice.call(document.querySelectorAll('article,main,[role=main],.article,.content,#content,.post'));
  cands.sort(function(a,b){ return (b.innerText||'').length-(a.innerText||'').length; });
  var el=(cands[0] && (cands[0].innerText||'').length>300)?cands[0]:(best||document.body);
  var text=((el && el.innerText)?el.innerText:(document.body&&document.body.innerText)||'').replace(/\n{3,}/g,'\n\n').trim();
  if(text.length>200000) text=text.slice(0,200000);
  return { title: document.title||'', url: location.href, content: text, excerpt: text.slice(0,160) };
 }catch(e){
  var t=(document.body&&document.body.innerText)||'';
  return { title: document.title||'', url: location.href, content: t.slice(0,200000), excerpt: t.slice(0,160) };
 }
})();";

    private async Task SaveCurrentToReadLaterAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("稍后读", "没有打开的网页。"); return; }
        try
        {
            Status.Text = "正在提取正文并加入稍后读…";
            string result = await core.ExecuteScriptAsync(ExtractArticleScript);
            string title = "", url = core.Source, content = "", excerpt = "";
            if (!string.IsNullOrWhiteSpace(result))
            {
                using var doc = JsonDocument.Parse(result);
                var r = doc.RootElement;
                if (r.ValueKind == JsonValueKind.Object)
                {
                    title = r.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                    url = r.TryGetProperty("url", out var u) ? u.GetString() ?? core.Source : core.Source;
                    content = r.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                    excerpt = r.TryGetProperty("excerpt", out var e) ? e.GetString() ?? "" : "";
                }
                else if (r.ValueKind == JsonValueKind.String)
                {
                    content = r.GetString() ?? "";
                }
            }
            if (string.IsNullOrWhiteSpace(content)) content = "（未能提取到正文文本，可能是动态页面或需要登录。）";
            var item = new ReadLaterItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = string.IsNullOrWhiteSpace(title) ? url : title.Trim(),
                Url = url,
                Content = content,
                Excerpt = string.IsNullOrWhiteSpace(excerpt) ? content.Replace("\n", " ").Trim().Substring(0, Math.Min(160, content.Length)) : excerpt,
                SavedAt = DateTime.Now
            };
            ReadLaterStore.Upsert(item);
            Status.Text = "已加入稍后读：" + item.Title;
            AppLog.Write("READLATER", "保存：" + item.Title + " (" + item.Url + ")");
        }
        catch (Exception ex)
        {
            AppLog.Write("READLATER", ex.ToString());
            await ShowMessageAsync("稍后读保存失败", ex.Message);
        }
    }

    private ListViewItem MakeReadLaterRow(ReadLaterItem it)
    {
        var sp = new StackPanel { Spacing = 2, Margin = new Thickness(0, 5, 0, 5) };
        sp.Children.Add(new TextBlock { Text = it.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 310 });
        sp.Children.Add(new TextBlock { Text = it.Excerpt ?? "", Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap, MaxWidth = 310, MaxLines = 2 });
        sp.Children.Add(new TextBlock { Text = it.SavedAt.ToString("yyyy-MM-dd HH:mm") + " · " + it.Url, Opacity = 0.5, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 310 });
        return new ListViewItem { Content = sp, Tag = it };
    }

    private async Task ShowReadLaterAsync()
    {
        var all = ReadLaterStore.Load();
        var search = new TextBox { PlaceholderText = "全文搜索标题、正文、网址…", Margin = new Thickness(0, 0, 0, 8) };
        var list = new ListView { MaxHeight = 430, Width = 340, SelectionMode = ListViewSelectionMode.Single };
        var readerTitle = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, FontSize = 16 };
        var readerMeta = new TextBlock { Opacity = 0.6, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var readerBody = new TextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22 };
        var notesBox = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 90, PlaceholderText = "笔记 / 标注（会随条目保存，参与全文搜索）", FontSize = 13 };
        var readerScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 430, Content = new StackPanel { Spacing = 8, Children = { readerTitle, readerMeta, readerBody, new TextBlock { Text = "笔记", Opacity = 0.7, FontSize = 12 }, notesBox } } };

        void Render()
        {
            string q = (search.Text ?? "").Trim();
            IEnumerable<ReadLaterItem> view = all;
            if (q.Length > 0)
                view = all.Where(x => (x.Title + "\n" + x.Content + "\n" + x.Url + "\n" + (x.Notes ?? "")).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            list.Items.Clear();
            foreach (var it in view.Take(300)) list.Items.Add(MakeReadLaterRow(it));
            if (list.Items.Count == 0)
                list.Items.Add(new ListViewItem { Content = new TextBlock { Text = q.Length > 0 ? "没有匹配的文章。" : "还没有保存的文章。打开网页后点“保存当前页”。", Opacity = 0.6 }, IsEnabled = false });
        }

        ReadLaterItem Selected() => (list.SelectedItem as ListViewItem)?.Tag as ReadLaterItem;

        list.SelectionChanged += (_, _) =>
        {
            var it = Selected();
            if (it == null) return;
            readerTitle.Text = it.Title;
            readerMeta.Text = it.SavedAt.ToString("yyyy-MM-dd HH:mm") + " · " + it.Url;
            readerBody.Text = it.Content;
            notesBox.Text = it.Notes ?? "";
        };
        var saveBtn = new Button { Content = "保存当前页" };
        var openBtn = new Button { Content = "打开链接" };
        var delBtn = new Button { Content = "删除" };
        var saveNotesBtn = new Button { Content = "保存笔记" };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { saveBtn, openBtn, delBtn, saveNotesBtn } };

        search.TextChanged += (_, _) => Render();

        saveNotesBtn.Click += (_, _) =>
        {
            var it = Selected();
            if (it == null) return;
            it.Notes = notesBox.Text ?? "";
            ReadLaterStore.Upsert(it);
            all = ReadLaterStore.Load();
            Render();
            Status.Text = "已保存笔记：" + it.Title;
        };

        saveBtn.Click += async (_, _) =>
        {
            await SaveCurrentToReadLaterAsync();
            all.Clear(); all.AddRange(ReadLaterStore.Load()); Render();
        };
        openBtn.Click += (_, _) =>
        {
            var it = Selected();
            if (it != null) { CreateTab(it.Url); }
        };
        delBtn.Click += (_, _) =>
        {
            var it = Selected();
            if (it == null) return;
            ReadLaterStore.Remove(it.Id);
            all.RemoveAll(x => x.Id == it.Id);
            Render();
            readerTitle.Text = ""; readerMeta.Text = ""; readerBody.Text = ""; notesBox.Text = "";
        };

        var left = new StackPanel { Spacing = 4, Width = 350, Children = { search, list, btnRow } };
        var grid = new Grid { ColumnSpacing = 14, MinWidth = 760 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(left, 0); Grid.SetColumn(readerScroll, 1);
        grid.Children.Add(left); grid.Children.Add(readerScroll);

        Render();
        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "稍后读 · 本地全文知识库（" + all.Count + "）",
            Content = grid,
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        await dlg.ShowAsync();
    }
}
