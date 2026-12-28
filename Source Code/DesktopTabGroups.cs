using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Chaoguang.Desktop;

// ===================== 标签页组：分组着色 / 折叠 / 整组关闭 / 会话持久化 =====================
public sealed partial class MainWindow
{
    private sealed class TabGroupInfo
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "新分组";
        public string Color { get; set; } = "#2F7BFF";
        public bool Collapsed { get; set; }
    }

    private static readonly string[] TabGroupColors =
    {
        "#2F7BFF", "#E81123", "#107C10", "#FFB900", "#8764B8", "#00B7C3"
    };

    private readonly List<TabGroupInfo> tabGroups = new();
    private bool rebuildingTabStrip;

    private TabGroupInfo FindTabGroup(string id) => string.IsNullOrEmpty(id) ? null : tabGroups.FirstOrDefault(g => g.Id == id);

    private static SolidColorBrush GroupBrush(string hex, byte alpha = 255)
    {
        try
        {
            string value = (hex ?? "").TrimStart('#');
            if (value.Length == 6 && byte.TryParse(value.Substring(0, 2), System.Globalization.NumberStyles.HexNumber, null, out byte r)
                && byte.TryParse(value.Substring(2, 2), System.Globalization.NumberStyles.HexNumber, null, out byte g)
                && byte.TryParse(value.Substring(4, 2), System.Globalization.NumberStyles.HexNumber, null, out byte b))
                return new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
        }
        catch { }
        return new SolidColorBrush(Microsoft.UI.Colors.SteelBlue);
    }

    private async Task LoadTabGroupsAsync()
    {
        try
        {
            string path = Path.Combine(appDataPath, "tab-groups.json");
            if (!File.Exists(path)) return;
            var loaded = await Task.Run(() => System.Text.Json.JsonSerializer.Deserialize<List<TabGroupInfo>>(File.ReadAllText(path)));
            if (loaded != null)
            {
                tabGroups.Clear();
                foreach (var g in loaded.Where(g => g != null && !string.IsNullOrWhiteSpace(g.Id)))
                {
                    if (string.IsNullOrWhiteSpace(g.Name)) g.Name = "新分组";
                    if (string.IsNullOrWhiteSpace(g.Color)) g.Color = TabGroupColors[0];
                    tabGroups.Add(g);
                }
            }
        }
        catch { }
    }

    private async Task SaveTabGroupsAsync()
    {
        if (privateMode) return;
        try { await SaveListAsync("tab-groups.json", tabGroups); }
        catch { }
    }

    private void ApplyTabGroupVisual(BrowserTab tab)
    {
        if (tab?.Item == null) return;
        var group = FindTabGroup(tab.GroupId);
        if (group == null)
        {
            if (string.IsNullOrWhiteSpace(tab.ContainerId)) tab.Item.IconSource = null;
            ToolTipService.SetToolTip(tab.Item, null);
            return;
        }
        if (string.IsNullOrWhiteSpace(tab.ContainerId))
        {
            tab.Item.IconSource = new FontIconSource
            {
                Glyph = "\u25CF",
                FontSize = 10,
                Foreground = GroupBrush(group.Color)
            };
        }
        ToolTipService.SetToolTip(tab.Item, group.Name + "（" + tab.Title + "）");
        AutomationProperties.SetHelpText(tab.Item, "标签页组：" + group.Name);
    }

    // 根据标签顺序与折叠状态重建标签条；折叠组以单个可展开的分组条占位，底层标签与 WebView 保持不变。
    private void RebuildTabStrip()
    {
        if (Tabs == null) return;
        try
        {
            var previous = Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem;
            var selectedTab = browserTabs.FirstOrDefault(t => ReferenceEquals(t.Item, previous));
            rebuildingTabStrip = true;
            Tabs.TabItems.Clear();
            var shown = new HashSet<BrowserTab>();
            foreach (var tab in browserTabs)
            {
                var group = FindTabGroup(tab.GroupId);
                if (group == null || !group.Collapsed)
                {
                    Tabs.TabItems.Add(tab.Item);
                    shown.Add(tab);
                }
                else if (tab.GroupId != null && !shown.Any(t => t.GroupId == tab.GroupId))
                {
                    var chipButton = new Button
                    {
                        Content = "▶ " + group.Name + " (" + browserTabs.Count(t => t.GroupId == group.Id) + ")",
                        Foreground = GroupBrush(group.Color),
                        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(2, 0, 2, 0),
                        FontSize = 12
                    };
                    chipButton.Click += (_, _) => ExpandTabGroup(group.Id);
                    AutomationProperties.SetName(chipButton, "展开标签页组：" + group.Name);
                    var chip = new Microsoft.UI.Xaml.Controls.TabViewItem
                    {
                        IsClosable = false,
                        Header = chipButton,
                        IconSource = new FontIconSource { Glyph = "\u25CF", FontSize = 10, Foreground = GroupBrush(group.Color) },
                        Tag = group
                    };
                    var flyout = new MenuFlyout();
                    var expand = new MenuFlyoutItem { Text = "展开分组" };
                    expand.Click += (_, _) => ExpandTabGroup(group.Id);
                    var close = new MenuFlyoutItem { Text = "关闭整个分组" };
                    close.Click += (_, _) => _ = CloseTabGroupAsync(group.Id);
                    flyout.Items.Add(expand); flyout.Items.Add(close);
                    chip.ContextFlyout = flyout;
                    chip.Tapped += (_, _) => ExpandTabGroup(group.Id);
                    Tabs.TabItems.Add(chip);
                    shown.Add(tab);
                }
            }
            // 选中真实标签前保持重建标志，避免分组占位条被选中时误触发展开。
            if (selectedTab != null && Tabs.TabItems.Contains(selectedTab.Item)) Tabs.SelectedItem = selectedTab.Item;
            else
            {
                var firstReal = Tabs.TabItems.OfType<Microsoft.UI.Xaml.Controls.TabViewItem>()
                    .FirstOrDefault(item => item.Tag is not TabGroupInfo);
                if (firstReal != null) Tabs.SelectedItem = firstReal;
                else if (Tabs.TabItems.Count > 0) Tabs.SelectedIndex = 0;
            }
            rebuildingTabStrip = false;
            ApplyTabAutomation();
            ShowActiveTab();
        }
        catch (Exception ex) { rebuildingTabStrip = false; Trace("RebuildTabStrip: " + ex.Message); }
    }

    private void CollapseTabGroup(string groupId)
    {
        var group = FindTabGroup(groupId);
        if (group == null) return;
        var members = browserTabs.Where(t => t.GroupId == groupId).ToList();
        if (members.Count == 0) return;
        var active = browserTabs.FirstOrDefault(t => ReferenceEquals(t.Item, Tabs.SelectedItem));
        if (active != null && members.Contains(active))
        {
            var outside = browserTabs.FirstOrDefault(t => t.GroupId != groupId && Tabs.TabItems.Contains(t.Item));
            if (outside == null) { Status.Text = "请先保留至少一个分组外的标签，才能折叠该分组。"; return; }
            Tabs.SelectedItem = outside.Item;
        }
        group.Collapsed = true;
        RebuildTabStrip();
        _ = SaveTabGroupsAsync();
    }

    private void ExpandTabGroup(string groupId)
    {
        var group = FindTabGroup(groupId);
        if (group == null || !group.Collapsed) return;
        group.Collapsed = false;
        RebuildTabStrip();
        _ = SaveTabGroupsAsync();
    }

    private async Task CloseTabGroupAsync(string groupId)
    {
        var group = FindTabGroup(groupId);
        if (group == null) return;
        var members = browserTabs.Where(t => t.GroupId == groupId && !t.Pinned).ToList();
        if (members.Count == 0) return;
        var confirm = new ContentDialog
        {
            XamlRoot = Tabs.XamlRoot,
            Title = "关闭标签页组",
            Content = "确定关闭分组“" + group.Name + "”中的 " + members.Count + " 个标签吗？",
            PrimaryButtonText = "关闭",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;
        group.Collapsed = false;
        foreach (var tab in members) RemoveTab(tab);
        RebuildTabStrip();
        SaveSession();
    }

    private async Task<string> CreateTabGroupAsync(string initialName = "新分组")
    {
        var nameBox = new TextBox { Header = "分组名称", Text = initialName };
        var colorCombo = new ComboBox { Header = "分组颜色", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var swatch in TabGroupColors)
        {
            var item = new ComboBoxItem { Content = "●", Foreground = GroupBrush(swatch), Tag = swatch };
            colorCombo.Items.Add(item);
        }
        colorCombo.SelectedIndex = 0;
        var panel = new StackPanel { Spacing = 8, MinWidth = 280 };
        panel.Children.Add(nameBox); panel.Children.Add(colorCombo);
        var dialog = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "新建标签页组", Content = panel, PrimaryButtonText = "创建", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return null;
        string name = nameBox.Text.Trim();
        if (string.IsNullOrEmpty(name)) { Status.Text = "分组名称不能为空。"; return null; }
        string color = (colorCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? TabGroupColors[0];
        var group = new TabGroupInfo { Name = name, Color = color };
        tabGroups.Add(group);
        await SaveTabGroupsAsync();
        return group.Id;
    }

    private void PopulateTabGroupSubmenu(MenuFlyoutSubItem sub, BrowserTab tab)
    {
        sub.Items.Clear();
        var create = new MenuFlyoutItem { Text = "新建分组…" };
        create.Click += async (_, _) =>
        {
            string id = await CreateTabGroupAsync();
            if (id == null) return;
            tab.GroupId = id;
            ApplyTabGroupVisual(tab);
            SaveSession();
        };
        sub.Items.Add(create);

        foreach (var group in tabGroups)
        {
            var mi = new MenuFlyoutItem { Text = (tab.GroupId == group.Id ? "✓ " : "") + group.Name, Tag = group.Id };
            mi.Click += (_, _) =>
            {
                tab.GroupId = tab.GroupId == group.Id ? null : group.Id;
                ApplyTabGroupVisual(tab);
                RebuildTabStrip();
                SaveSession();
            };
            sub.Items.Add(mi);
        }
        if (!string.IsNullOrWhiteSpace(tab.GroupId))
        {
            var remove = new MenuFlyoutItem { Text = "移出当前分组" };
            remove.Click += (_, _) => { tab.GroupId = null; ApplyTabGroupVisual(tab); RebuildTabStrip(); SaveSession(); };
            sub.Items.Add(remove);
            var group = FindTabGroup(tab.GroupId);
            if (group != null)
            {
                var collapse = new MenuFlyoutItem { Text = group.Collapsed ? "展开当前分组" : "折叠当前分组" };
                collapse.Click += (_, _) => { if (group.Collapsed) ExpandTabGroup(group.Id); else CollapseTabGroup(group.Id); };
                var close = new MenuFlyoutItem { Text = "关闭整个分组" };
                close.Click += (_, _) => _ = CloseTabGroupAsync(group.Id);
                sub.Items.Add(collapse); sub.Items.Add(close);
            }
        }
        var manage = new MenuFlyoutItem { Text = "管理所有分组…" };
        manage.Click += (_, _) => _ = ShowManageTabGroupsAsync();
        sub.Items.Add(manage);
    }


    private async Task ShowManageTabGroupsAsync()
    {
        var host = new StackPanel { Spacing = 8, Padding = new Thickness(4) };
        var dialog = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "标签页组", Content = new ScrollViewer { Content = host, MaxHeight = 480 }, CloseButtonText = "关闭" };
        void WithManagerClosed(Func<Task> work)
        {
            dialog.Hide();
            RunAfterDialogCloses(async () =>
            {
                try { await work(); }
                catch (Exception ex) { Status.Text = "操作失败：" + ex.Message; }
                _ = ShowManageTabGroupsAsync();
            });
        }

        void Render()
        {
            host.Children.Clear();
            if (tabGroups.Count == 0) host.Children.Add(new TextBlock { Text = "还没有标签页组。在标签上右键 →「标签页组」→「新建分组…」即可创建。", Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
            foreach (var group in tabGroups.ToArray())
            {
                int count = browserTabs.Count(t => t.GroupId == group.Id);
                var row = new Grid { Padding = new Thickness(6), ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                label.Children.Add(new FontIcon { Glyph = "\u25CF", FontSize = 12, Foreground = GroupBrush(group.Color) });
                label.Children.Add(new TextBlock { Text = group.Name + "（" + count + " 个标签）", VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(label, 0);
                row.Children.Add(label);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                var toggle = new Button { Content = group.Collapsed ? "展开" : "折叠", Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
                toggle.Click += (_, _) => { if (group.Collapsed) ExpandTabGroup(group.Id); else CollapseTabGroup(group.Id); Render(); };
                var edit = new Button { Content = "编辑", Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
                edit.Click += (_, _) => WithManagerClosed(async () =>
                {
                    var nameBox = new TextBox { Header = "分组名称", Text = group.Name };
                    var colorCombo = new ComboBox { Header = "分组颜色", HorizontalAlignment = HorizontalAlignment.Stretch };
                    foreach (var c in TabGroupColors) colorCombo.Items.Add(new ComboBoxItem { Content = "●", Foreground = GroupBrush(c), Tag = c });
                    colorCombo.SelectedIndex = Math.Max(0, Array.IndexOf(TabGroupColors, group.Color));
                    var p = new StackPanel { Spacing = 8, MinWidth = 260 };
                    p.Children.Add(nameBox); p.Children.Add(colorCombo);
                    var d = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "编辑标签页组", Content = p, PrimaryButtonText = "保存", CloseButtonText = "取消" };
                    if (await d.ShowAsync() != ContentDialogResult.Primary) return;
                    if (!string.IsNullOrWhiteSpace(nameBox.Text)) group.Name = nameBox.Text.Trim();
                    group.Color = (colorCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? group.Color;
                    foreach (var t in browserTabs.Where(t => t.GroupId == group.Id)) ApplyTabGroupVisual(t);
                    RebuildTabStrip();
                    await SaveTabGroupsAsync();
                });
                var close = new Button { Content = "关闭标签", Padding = new Thickness(6, 2, 6, 2), FontSize = 12, IsEnabled = count > 0 };
                close.Click += (_, _) => WithManagerClosed(() => CloseTabGroupAsync(group.Id));
                var del = new Button { Content = "删除分组", Padding = new Thickness(6, 2, 6, 2), FontSize = 12 };
                del.Click += (_, _) => WithManagerClosed(async () =>
                {
                    var d = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "删除分组", Content = "删除分组“" + group.Name + "”？其中的标签会保留，仅解除分组。", PrimaryButtonText = "删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close };
                    if (await d.ShowAsync() != ContentDialogResult.Primary) return;
                    foreach (var t in browserTabs.Where(t => t.GroupId == group.Id)) { t.GroupId = null; ApplyTabGroupVisual(t); }
                    tabGroups.Remove(group);
                    RebuildTabStrip();
                    await SaveTabGroupsAsync();
                });
                actions.Children.Add(toggle); actions.Children.Add(edit); actions.Children.Add(close); actions.Children.Add(del);
                Grid.SetColumn(actions, 1);
                row.Children.Add(actions);
                host.Children.Add(row);
            }
            var add = new Button { Content = "＋ 新建分组", HorizontalAlignment = HorizontalAlignment.Left };
            add.Click += (_, _) => WithManagerClosed(() => CreateTabGroupAsync());
            host.Children.Add(add);
        }
        Render();
        _ = dialog.ShowAsync();
    }
}
