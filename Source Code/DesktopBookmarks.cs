using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Chaoguang.Desktop;

// ===================== 收藏夹管理：文件夹 / 搜索 / 编辑 / Netscape HTML 导入导出 =====================
public sealed partial class MainWindow
{
    private static string NormalizeBookmarkFolder(string folder)
    {
        var parts = (folder ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim()).Where(p => p.Length > 0);
        return string.Join("/", parts);
    }

    private List<string> BookmarkFolders()
    {
        return bookmarkFolders.Select(NormalizeBookmarkFolder)
            .Concat(bookmarks.Select(b => NormalizeBookmarkFolder(b.Folder)))
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private async Task LoadBookmarkFoldersAsync()
    {
        try
        {
            string path = Path.Combine(appDataPath, "bookmark-folders.json");
            if (File.Exists(path))
            {
                var loaded = await Task.Run(() => System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)));
                if (loaded != null)
                    foreach (var name in loaded.Select(NormalizeBookmarkFolder).Where(f => f.Length > 0))
                        if (!bookmarkFolders.Contains(name, StringComparer.OrdinalIgnoreCase)) bookmarkFolders.Add(name);
            }
        }
        catch { }
    }

    private async Task SaveBookmarkFoldersAsync()
    {
        await SaveListAsync("bookmark-folders.json", bookmarkFolders);
    }

    private async Task SaveBookmarksAsync()
    {
        await SaveListAsync("bookmarks.json", bookmarks);
        await SaveBookmarkFoldersAsync();
        RefreshBookmarkBar();
        UpdateBookmarkBarVisibility();
    }

    private ComboBox BuildBookmarkFolderCombo(string selected)
    {
        var combo = new ComboBox { Header = "文件夹", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 220 };
        combo.Items.Add("（根目录）");
        foreach (var folder in BookmarkFolders()) combo.Items.Add(folder);
        combo.Items.Add("＋ 新建文件夹…");
        string norm = NormalizeBookmarkFolder(selected);
        combo.SelectedIndex = string.IsNullOrEmpty(norm) ? 0 : (BookmarkFolders().IndexOf(norm) is int idx && idx >= 0 ? idx + 1 : 0);
        return combo;
    }

    private async Task<bool> EditBookmarkDialogAsync(BookmarkItem item, bool isNew)
    {
        string initialFolder = NormalizeBookmarkFolder(item.Folder);
        var titleBox = new TextBox { Header = "名称", Text = item.Title ?? "" };
        var urlBox = new TextBox { Header = "网址", Text = item.Url ?? "", IsReadOnly = !isNew };
        var folderCombo = BuildBookmarkFolderCombo(initialFolder);
        var newFolderBox = new TextBox { Header = "新文件夹名称（可用 / 表示多级）", PlaceholderText = "例如：工作/资料", Visibility = Visibility.Collapsed };
        var newFolderIndex = folderCombo.Items.Count - 1;
        folderCombo.SelectionChanged += (_, _) =>
        {
            newFolderBox.Visibility = folderCombo.SelectedIndex == newFolderIndex ? Visibility.Visible : Visibility.Collapsed;
        };
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(titleBox); panel.Children.Add(urlBox); panel.Children.Add(folderCombo); panel.Children.Add(newFolderBox);
        var dialog = MakeDialog(isNew ? "添加收藏" : "编辑收藏", panel, 420, 620,
            primaryText: "保存", closeText: "取消");
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        string title = titleBox.Text.Trim();
        string url = (urlBox.Text ?? "").Trim();
        if (string.IsNullOrWhiteSpace(title)) { Status.Text = "收藏名称不能为空。"; return false; }
        var candidate = new BookmarkItem { Title = title, Url = url };
        if (!IsValidBookmark(candidate)) { Status.Text = "请输入有效的 http/https 网址。"; return false; }
        if (bookmarks.Any(b => b.Url == url && !ReferenceEquals(b, item)))
        {
            Status.Text = "该网址已在收藏夹中。";
            return false;
        }
        bool createdFolder = folderCombo.SelectedIndex == newFolderIndex;
        string folder = createdFolder
            ? NormalizeBookmarkFolder(newFolderBox.Text)
            : (folderCombo.SelectedIndex <= 0 ? "" : folderCombo.SelectedItem as string ?? "");
        if (createdFolder && string.IsNullOrWhiteSpace(folder))
        {
            Status.Text = "请输入新文件夹名称。";
            return false;
        }
        if (createdFolder && !bookmarkFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)) bookmarkFolders.Add(folder);
        item.Title = title; item.Url = url; item.Folder = folder;
        return true;
    }

    private void ShowBookmarks(string initialFolder = null)
    {
        string selectedFolder = initialFolder;
        ContentDialog managerDialog = null;
        // WinUI 同一 XamlRoot 不允许同时打开两个 ContentDialog：先收起管理器，再执行子弹窗并重新打开。
        void WithManagerClosed(Func<Task> work, Func<string> reopenFolder = null)
        {
            managerDialog?.Hide();
            RunAfterDialogCloses(async () =>
            {
                try { await work(); }
                catch (Exception ex) { Status.Text = "操作失败：" + ex.Message; }
                ShowBookmarks(reopenFolder?.Invoke());
            });
        }
        var folderHost = new StackPanel { Spacing = 4, Padding = new Thickness(8) };
        var listHost = new StackPanel { Spacing = 6, Padding = new Thickness(8) };
        var searchBox = new TextBox { PlaceholderText = "搜索收藏的名称或网址…", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(searchBox, "搜索收藏");

        var root = new Grid { MinWidth = 660, MinHeight = 420 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(175) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var folderScroll = new ScrollViewer { Content = folderHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetColumn(folderScroll, 0); Grid.SetRow(folderScroll, 0);
        root.Children.Add(folderScroll);

        var rightPanel = new StackPanel { Spacing = 8, Padding = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(rightPanel, 1); Grid.SetRow(rightPanel, 0);
        root.Children.Add(rightPanel);
        rightPanel.Children.Add(searchBox);
        var listScroll = new ScrollViewer { Content = listHost, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 380 };
        rightPanel.Children.Add(listScroll);

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(8, 6, 8, 0) };
        Grid.SetColumnSpan(toolbar, 2); Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        void Render()
        {
            folderHost.Children.Clear();
            listHost.Children.Clear();
            string q = (searchBox.Text ?? "").Trim();

            Button FolderButton(string label, string value, bool active)
            {
                var b = new Button
                {
                    Content = label,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(8, 4, 8, 4),
                    Background = SelectedNavBrush(active),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(4)
                };
                AutomationProperties.SetName(b, "文件夹：" + label);
                b.Click += (_, _) => { selectedFolder = value; searchBox.Text = ""; Render(); };
                if (value != null && value != "")
                {
                    var flyout = new MenuFlyout();
                    var rename = new MenuFlyoutItem { Text = "重命名文件夹" };
                    rename.Click += (_, _) =>
                    {
                        string renamed = null;
                        WithManagerClosed(async () =>
                        {
                            var nameBox = new TextBox { Header = "新名称", Text = value };
                            var d = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "重命名文件夹", Content = nameBox, PrimaryButtonText = "保存", CloseButtonText = "取消" };
                            if (await d.ShowAsync() != ContentDialogResult.Primary) return;
                            string next = NormalizeBookmarkFolder(nameBox.Text);
                            if (string.IsNullOrEmpty(next)) { Status.Text = "文件夹名称不能为空。"; return; }
                            foreach (var bk in bookmarks.Where(b => NormalizeBookmarkFolder(b.Folder) == value)) bk.Folder = next;
                            int fi = bookmarkFolders.FindIndex(f => string.Equals(f, value, StringComparison.OrdinalIgnoreCase));
                            if (fi >= 0) bookmarkFolders[fi] = next; else bookmarkFolders.Add(next);
                            renamed = next;
                            await SaveBookmarksAsync();
                        }, () => selectedFolder == value ? renamed : selectedFolder);
                    };
                    var del = new MenuFlyoutItem { Text = "删除文件夹及其中收藏" };
                    del.Click += (_, _) => WithManagerClosed(async () =>
                    {
                        int count = bookmarks.Count(b => NormalizeBookmarkFolder(b.Folder) == value);
                        var d = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "删除文件夹", Content = "确定删除文件夹“" + value + "”及其中的 " + count + " 条收藏吗？", PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                        if (await d.ShowAsync() != ContentDialogResult.Primary) return;
                        bookmarks.RemoveAll(b => NormalizeBookmarkFolder(b.Folder) == value);
                        bookmarkFolders.RemoveAll(f => string.Equals(f, value, StringComparison.OrdinalIgnoreCase));
                        await SaveBookmarksAsync();
                    });
                    flyout.Items.Add(rename); flyout.Items.Add(del);
                    b.ContextFlyout = flyout;
                }
                return b;
            }

            folderHost.Children.Add(FolderButton("全部收藏", null, selectedFolder == null));
            folderHost.Children.Add(FolderButton("未分类", "", selectedFolder == ""));
            foreach (var folder in BookmarkFolders()) folderHost.Children.Add(FolderButton(folder, folder, selectedFolder == folder));

            var items = bookmarks.Where(b =>
                !string.IsNullOrEmpty(q)
                    ? (b.Title ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (b.Url ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (b.Folder ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                    : selectedFolder == null || NormalizeBookmarkFolder(b.Folder) == selectedFolder).ToList();
            if (items.Count == 0)
            {
                listHost.Children.Add(new TextBlock { Text = string.IsNullOrEmpty(q) ? "此文件夹暂无收藏。" : "没有匹配的收藏。", Opacity = 0.7, Margin = new Thickness(4, 8, 0, 0) });
                return;
            }
            foreach (var item in items)
            {
                var row = new Grid { Padding = new Thickness(4, 4, 4, 4), ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var info = new StackPanel { Orientation = Orientation.Vertical, Spacing = 2 };
                info.Children.Add(new TextBlock { Text = item.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                info.Children.Add(new TextBlock { Text = (string.IsNullOrWhiteSpace(item.Folder) ? "" : "[" + item.Folder + "] ") + item.Url, FontSize = 11, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
                Grid.SetColumn(info, 0);
                row.Children.Add(info);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                var open = new Button { Content = "打开", Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
                AutomationProperties.SetName(open, "打开收藏：" + item.Title);
                open.Click += (_, _) => { CreateTab(item.Url); };
                var edit = new Button { Content = "编辑", Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
                AutomationProperties.SetName(edit, "编辑收藏：" + item.Title);
                edit.Click += (_, _) => WithManagerClosed(async () =>
                {
                    if (await EditBookmarkDialogAsync(item, false)) await SaveBookmarksAsync();
                }, () => selectedFolder);
                var del = new Button { Content = "删除", Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
                AutomationProperties.SetName(del, "删除收藏：" + item.Title);
                del.Click += async (_, _) =>
                {
                    bookmarks.Remove(item);
                    await SaveBookmarksAsync();
                    Render();
                };
                actions.Children.Add(open); actions.Children.Add(edit); actions.Children.Add(del);
                Grid.SetColumn(actions, 1);
                row.Children.Add(actions);
                listHost.Children.Add(row);
            }
        }

        searchBox.TextChanged += (_, _) => Render();

        var add = new Button { Content = "添加当前页" };
        AutomationProperties.SetName(add, "添加当前页");
        add.Click += (_, _) => WithManagerClosed(async () =>
        {
            string url = Browser?.CoreWebView2?.Source;
            if (string.IsNullOrWhiteSpace(url) || url == "about:blank") { Status.Text = "当前没有可收藏的网页。"; return; }
            var item = new BookmarkItem { Title = Browser.CoreWebView2.DocumentTitle ?? url, Url = url, Folder = selectedFolder == null ? "" : selectedFolder };
            if (await EditBookmarkDialogAsync(item, true)) { bookmarks.Insert(0, item); await SaveBookmarksAsync(); }
        }, () => selectedFolder);
        var newFolder = new Button { Content = "新建文件夹" };
        AutomationProperties.SetName(newFolder, "新建文件夹");
        newFolder.Click += (_, _) =>
        {
            string created = null;
            WithManagerClosed(async () =>
            {
                var nameBox = new TextBox { Header = "文件夹名称（可用 / 表示多级）", PlaceholderText = "例如：工作/资料" };
                var d = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "新建文件夹", Content = nameBox, PrimaryButtonText = "创建", CloseButtonText = "取消" };
                if (await d.ShowAsync() != ContentDialogResult.Primary) return;
                created = NormalizeBookmarkFolder(nameBox.Text);
                if (string.IsNullOrEmpty(created)) { Status.Text = "文件夹名称不能为空。"; return; }
                if (!bookmarkFolders.Contains(created, StringComparer.OrdinalIgnoreCase)) bookmarkFolders.Add(created);
                await SaveBookmarkFoldersAsync();
                Status.Text = "已创建文件夹“" + created + "”，之后添加或编辑收藏时可选择它。";
            }, () => created);
        };
        var import = new Button { Content = "导入收藏…" };
        AutomationProperties.SetName(import, "导入收藏");
        import.Click += ImportBookmarks_Click;
        var export = new Button { Content = "导出收藏…" };
        AutomationProperties.SetName(export, "导出收藏");
        export.Click += ExportBookmarks_Click;
        toolbar.Children.Add(add); toolbar.Children.Add(newFolder); toolbar.Children.Add(import); toolbar.Children.Add(export);

        Render();
        managerDialog = MakeDialog("收藏夹", root, 660, 620);
        _ = managerDialog.ShowAsync();
    }

    // 标准 Netscape 书签 HTML（Chrome / Edge / Firefox 导出格式）解析，支持多级文件夹。
    private static List<BookmarkItem> ParseNetscapeBookmarks(string html)
    {
        var result = new List<BookmarkItem>();
        if (string.IsNullOrWhiteSpace(html)) return result;
        string decoded = WebUtility.HtmlDecode(html);
        var token = new Regex(@"<h3\b[^>]*>(.*?)</h3>|<a\b[^>]*href\s*=\s*[""']?([^""'\s>]+)[""']?[^>]*>(.*?)</a>|</dl\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var folders = new Stack<string>();
        foreach (Match m in token.Matches(decoded))
        {
            string lower = m.Value.ToLowerInvariant();
            if (lower.StartsWith("</dl"))
            {
                if (folders.Count > 0) folders.Pop();
            }
            else if (m.Groups[1].Success)
            {
                string name = Regex.Replace(m.Groups[1].Value, "<[^>]+>", "").Trim();
                folders.Push(name);
            }
            else if (m.Groups[2].Success)
            {
                string title = Regex.Replace(m.Groups[3].Value, "<[^>]+>", "").Trim();
                string url = m.Groups[2].Value.Trim();
                string folder = string.Join("/", folders.Reverse().Where(f => !string.IsNullOrWhiteSpace(f)));
                var item = new BookmarkItem { Title = title, Url = url, Folder = folder };
                if (IsValidBookmark(item)) result.Add(item);
            }
        }
        return result;
    }

    private string BuildNetscapeBookmarks()
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine("<TITLE>Bookmarks</TITLE>");
        sb.AppendLine("<H1>Bookmarks</H1>");
        sb.AppendLine("<DL><p>");
        var groups = bookmarks.GroupBy(b => NormalizeBookmarkFolder(b.Folder), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase).ToList();
        var activePath = new List<string>();
        foreach (var group in groups)
        {
            var parts = group.Key.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int common = 0;
            while (common < activePath.Count && common < parts.Length && string.Equals(activePath[common], parts[common], StringComparison.OrdinalIgnoreCase)) common++;
            for (int i = activePath.Count - 1; i >= common; i--) { sb.AppendLine(Indent(i) + "</DL><p>"); activePath.RemoveAt(i); }
            for (int i = common; i < parts.Length; i++)
            {
                sb.AppendLine(Indent(i) + "<DT><H3>" + WebUtility.HtmlEncode(parts[i]) + "</H3>");
                sb.AppendLine(Indent(i) + "<DL><p>");
                activePath.Add(parts[i]);
            }
            foreach (var b in group)
            {
                sb.AppendLine(Indent(activePath.Count) + "<DT><A HREF=\"" + WebUtility.HtmlEncode(b.Url) + "\">" + WebUtility.HtmlEncode(b.Title ?? b.Url) + "</A>");
            }
        }
        for (int i = activePath.Count - 1; i >= 0; i--) sb.AppendLine(Indent(i) + "</DL><p>");
        sb.AppendLine("</DL><p>");
        return sb.ToString();
    }

    private static string Indent(int level) => new string(' ', Math.Min(level, 12) * 4);
}
