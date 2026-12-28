using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Chaoguang.Desktop;

// AI 侧边助手：自带 OpenAI 兼容接口地址/密钥/模型；可在首次向导或设置中配置，可关闭；
// 未填写接口地址或密钥时 AiIsConfigured=false，侧边栏只提示配置，绝不发起任何网络请求。
// ===== AI 多接口 / 多模型 / 多会话归档：数据模型与本地 JSON 存储（仿 ReadLaterStore）=====
internal sealed class AiProvider
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public List<string> Models { get; set; } = new();
}

internal sealed class AiMsg
{
    public string Role { get; set; } = ""; // user / assistant / system
    public string Content { get; set; } = "";
    // 快捷动作的气泡短标签（如“📄 总结当前页”）；普通输入为 null，历史/气泡直接显示 Content。
    public string Display { get; set; }
    public DateTime At { get; set; }
}

internal sealed class AiConversation
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string Model { get; set; } = "";
    public List<AiMsg> Messages { get; set; } = new();
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

internal static class AiChatStore
{
    private static readonly object Gate = new();
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string ProvidersPath => Path.Combine(Dir, "ai-providers.json");
    private static string ConversationsPath => Path.Combine(Dir, "ai-conversations.json");

    private static List<AiProvider> _providers;
    private static List<AiConversation> _conversations;

    public static List<AiProvider> Providers { get { Ensure(); return _providers; } }
    public static List<AiConversation> Conversations { get { Ensure(); return _conversations; } }

    private static void Ensure()
    {
        if (_providers != null && _conversations != null) return;
        _providers = Load<List<AiProvider>>(ProvidersPath) ?? new List<AiProvider>();
        _conversations = Load<List<AiConversation>>(ConversationsPath) ?? new List<AiConversation>();
    }

    private static T Load<T>(string path) where T : class
    {
        lock (Gate)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var obj = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
                if (obj is List<AiProvider> provs && path == ProvidersPath)
                    foreach (var p in provs) p.ApiKey = SecretProtector.Unprotect(p.ApiKey);
                return obj;
            }
            catch (Exception ex) { AppLog.Write("AI", "读取失败 " + path + "：" + ex.Message); return null; }
        }
    }

    private static void Save<T>(string path, T data)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) { AppLog.Write("AI", "写入失败 " + path + "：" + ex.Message); }
        }
    }

    public static void PersistProviders() => Save(ProvidersPath, _providers ?? new List<AiProvider>());
    public static void PersistConversations() => Save(ConversationsPath, _conversations ?? new List<AiConversation>());

    public static AiProvider GetProvider(string id) => Providers.FirstOrDefault(p => p.Id == id);

    // 设置对话框保存时整体替换（含新增 / 编辑 / 删除）。
    public static void ReplaceProviders(List<AiProvider> list)
    {
        _providers = list ?? new List<AiProvider>();
        PersistProviders();
    }

    public static void UpsertConversation(AiConversation c)
    {
        Ensure();
        _conversations.RemoveAll(x => x.Id == c.Id);
        _conversations.Insert(0, c); // 最近更新的排最前
        if (_conversations.Count > 200) _conversations.RemoveRange(200, _conversations.Count - 200);
        PersistConversations();
    }
}

public sealed partial class MainWindow
{
    private static readonly HttpClient AiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

    private Grid aiLayer;
    private Border aiDrawer;
    private StackPanel aiChatPanel;
    private TextBox aiInput;
    private ComboBox aiProviderBox;
    private ComboBox aiModelBox;
    private AiConversation activeConv;
    private bool aiSelectorsSyncing;
    private bool aiMigrated;

    private bool AiIsConfigured
    {
        get
        {
            // 迁移先于启用判断：即使当前是关闭状态，也先把旧版单接口配置导入多接口存储，便于之后直接启用。
            AiEnsureMigrated();
            if (!preferences.AiEnabled) return false;
            return AiChatStore.Providers.Any(p =>
                !string.IsNullOrWhiteSpace(p.Endpoint) &&
                !string.IsNullOrWhiteSpace(p.ApiKey) &&
                p.Models != null && p.Models.Any(m => !string.IsNullOrWhiteSpace(m)));
        }
    }

    // 首次使用多接口存储时，把旧的单接口 preferences 配置迁移成一个“默认接口”。
    private void AiEnsureMigrated()
    {
        if (aiMigrated) return;
        aiMigrated = true;
        try
        {
            var provs = AiChatStore.Providers;
            if (provs.Count == 0)
            {
                var ep = (preferences.AiEndpoint ?? "").Trim();
                var key = (preferences.AiApiKey ?? "").Trim();
                var model = (preferences.AiModel ?? "").Trim();
                if (!string.IsNullOrWhiteSpace(ep) || !string.IsNullOrWhiteSpace(key))
                {
                    var models = new List<string>();
                    if (!string.IsNullOrWhiteSpace(model)) models.Add(model);
                    if (models.Count == 0) models.Add("gpt-4o-mini");
                    provs.Add(new AiProvider
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = "默认接口",
                        Endpoint = ep,
                        ApiKey = key,
                        Models = models
                    });
                    AiChatStore.PersistProviders();
                }
            }
        }
        catch (Exception ex) { AppLog.Write("AI", "迁移旧 AI 配置失败：" + ex.Message); }
    }

    private AiProvider AiDefaultProvider()
    {
        var provs = AiChatStore.Providers;
        return provs.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Endpoint) && !string.IsNullOrWhiteSpace(p.ApiKey))
               ?? provs.FirstOrDefault();
    }

    private string AiProviderName(string id) => AiChatStore.GetProvider(id)?.Name ?? "已删除的接口";

    // 侧边栏明暗配色：跟随应用 / 系统主题（RootGrid.ActualTheme），与下载/历史抽屉共用统一材质与不透明 fallback。
    private bool AiIsDark => RootGrid != null && RootGrid.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark;
    private Brush AiDrawerBg() => DrawerBackgroundBrush();
    private Brush AiDrawerBorder() => DrawerBorderBrush();
    private SolidColorBrush AiAssistantBg() => new(AiIsDark ? Windows.UI.Color.FromArgb(255, 0x2D, 0x2D, 0x2D) : Windows.UI.Color.FromArgb(255, 0xE9, 0xE9, 0xEB));
    private SolidColorBrush AiAssistantFg() => new(AiIsDark ? Microsoft.UI.Colors.White : Windows.UI.Color.FromArgb(255, 0x1B, 0x1B, 0x1F));

    // 设置 → “AI 侧边助手（可选）”分区；对话框关闭时统一保存。
    private void BuildAiSettings(StackPanel panel, ContentDialog owner)
    {
        AiEnsureMigrated();

        panel.Children.Add(new TextBlock
        {
            Text = "AI 侧边助手（可选）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 0)
        });

        var enable = new ToggleSwitch { Header = "启用 AI 侧边助手", IsOn = preferences.AiEnabled };
        panel.Children.Add(enable);

        // 工作副本：编辑期间只改内存，对话框关闭时整体写回 AiChatStore。
        var work = AiChatStore.Providers.Select(p => new AiProvider
        {
            Id = p.Id,
            Name = p.Name,
            Endpoint = p.Endpoint,
            ApiKey = p.ApiKey,
            Models = new List<string>(p.Models ?? new List<string>())
        }).ToList();
        if (work.Count == 0)
            work.Add(new AiProvider { Id = Guid.NewGuid().ToString("N"), Name = "", Endpoint = "", ApiKey = "", Models = new List<string>() });

        var cardsHost = new StackPanel { Spacing = 4 };
        panel.Children.Add(cardsHost);

        void RebuildCards()
        {
            cardsHost.Children.Clear();
            foreach (var p in work)
            {
                var captured = p;
                cardsHost.Children.Add(MakeAiProviderCard(captured, () =>
                {
                    work.Remove(captured);
                    RebuildCards();
                }));
            }
        }

        var addBtn = new Button { Content = "＋ 添加一个接口", Margin = new Thickness(0, 4, 0, 8) };
        addBtn.Click += (_, _) =>
        {
            work.Add(new AiProvider { Id = Guid.NewGuid().ToString("N"), Name = "", Endpoint = "", ApiKey = "", Models = new List<string>() });
            RebuildCards();
        };
        panel.Children.Add(addBtn);

        var hint = new TextBlock
        {
            Text = "可配置多个 OpenAI 兼容接口（名称 / 地址 / 密钥 / 多个模型，模型每行一个），并在每个对话顶部选择该对话使用的接口与模型。仅当“启用”且所选接口的地址、密钥、模型均填写时才会发起请求；请求由你配置的服务发出，浏览器不内置密钥。接口与密钥保存在本机 ai-providers.json，启用状态保存在 preferences.json；全部留空或关闭开关时不会联网。也可在首次使用向导中设置一个默认接口。",
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(hint);

        RebuildCards();

        if (owner != null)
        {
            owner.Closed += async (_, _) =>
            {
                try
                {
                    var toSave = work
                        .Where(p => !string.IsNullOrWhiteSpace(p.Endpoint)
                                 || !string.IsNullOrWhiteSpace(p.ApiKey)
                                 || (p.Models != null && p.Models.Count > 0))
                        .Select((p, i) => new AiProvider
                        {
                            Id = string.IsNullOrWhiteSpace(p.Id) ? Guid.NewGuid().ToString("N") : p.Id,
                            Name = string.IsNullOrWhiteSpace(p.Name) ? ("接口 " + (i + 1)) : p.Name.Trim(),
                            Endpoint = (p.Endpoint ?? "").Trim(),
                            ApiKey = SecretProtector.Protect(p.ApiKey ?? ""),
                            Models = (p.Models ?? new List<string>())
                                        .Where(m => !string.IsNullOrWhiteSpace(m))
                                        .Select(m => m.Trim()).ToList()
                        }).ToList();

                    AiChatStore.ReplaceProviders(toSave);

                    // 回写首个有效接口到旧单接口字段，保持向导 / 旧版本一致，也避免迁移逻辑把已删除接口重新导入。
                    var first = toSave.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Endpoint) && !string.IsNullOrWhiteSpace(p.ApiKey));
                    preferences.AiEnabled = enable.IsOn;
                    preferences.AiEndpoint = first?.Endpoint ?? "";
                    preferences.AiApiKey = SecretProtector.Protect(first?.ApiKey ?? "");
                    preferences.AiModel = first?.Models?.FirstOrDefault() ?? "";
                    await SavePreferencesAsync();

                    try { AiSyncSelectors(); } catch { }
                }
                catch (Exception ex) { AppLog.Write("AI", "保存设置失败：" + ex.Message); }
            };
        }
    }

    // 单个接口的编辑卡片；直接双向更新传入的 provider 对象，删除通过 onDelete 回调通知宿主重建。
    private Border MakeAiProviderCard(AiProvider p, Action onDelete)
    {
        var nameBox = new TextBox { Header = "接口名称", Text = p.Name ?? "" };
        var epBox = new TextBox
        {
            Header = "接口地址（OpenAI 兼容，如 https://api.openai.com/v1 或 https://api.deepseek.com/v1）",
            Text = p.Endpoint ?? ""
        };
        var keyBox = new PasswordBox { Header = "API 密钥", Password = p.ApiKey ?? "" };
        var modelsBox = new TextBox
        {
            Header = "模型列表（每行一个；对话顶部可切换本对话用哪个模型）",
            Text = string.Join("\n", p.Models ?? new List<string>()),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 58,
            MaxHeight = 150
        };
        ScrollViewer.SetVerticalScrollBarVisibility(modelsBox, ScrollBarVisibility.Auto);

        nameBox.TextChanged += (_, _) => p.Name = nameBox.Text;
        epBox.TextChanged += (_, _) => p.Endpoint = epBox.Text?.Trim() ?? "";
        keyBox.PasswordChanged += (_, _) => p.ApiKey = keyBox.Password ?? "";
        modelsBox.TextChanged += (_, _) =>
        {
            p.Models = (modelsBox.Text ?? "").Replace("\r", "").Split('\n')
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        };

        var del = new Button
        {
            Content = "\uE738",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 6, 8, 6),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(8, 0, 0, 0)
        };
        ToolTipService.SetToolTip(del, "删除此接口");
        del.Click += (_, _) => onDelete?.Invoke();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(nameBox, 0);
        Grid.SetColumn(del, 1);
        head.Children.Add(nameBox);
        head.Children.Add(del);

        var sp = new StackPanel { Spacing = 6 };
        sp.Children.Add(head);
        sp.Children.Add(epBox);
        sp.Children.Add(keyBox);
        sp.Children.Add(modelsBox);

        return new Border
        {
            Background = AiAssistantBg(),
            BorderBrush = AiDrawerBorder(),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = sp
        };
    }

    private void ShowAiSidebar()
    {
        try
        {
            if (aiLayer == null) EnsureAiLayer();
            bool show = aiLayer.Visibility != Visibility.Visible;
            if (!show) { CloseAiSidebar(); return; }
            ResetSidebarCloseState();
            CloseOtherSidebars(SidebarKind.Ai);
            EnsureSharedSidebarDim();
            aiLayer.Visibility = Visibility.Visible;
            sharedSidebarDim.Visibility = Visibility.Visible;
            activeSidebar = SidebarKind.Ai;
            AnimateSidebar(aiDrawerTransform, 360, 0);
            UpdateCefHostBounds();
            AiEnsureMigrated();
            AiApplyChromeTheme();
            AiSyncSelectors();
            if (activeConv == null) EnsureActiveConversation();
            AiRenderConversation();
            aiInput?.Focus(FocusState.Programmatic);
        }
        catch (Exception ex) { Status.Text = "打开 AI 助手失败：" + ex.Message; }
    }

    private void CloseAiSidebar()
    {
        if (aiLayer == null || aiLayer.Visibility != Visibility.Visible) return;
        BeginSidebarClose();
        if (activeSidebar == SidebarKind.Ai) activeSidebar = SidebarKind.None;
        UpdateCefHostBounds();
        AnimateSidebar(aiDrawerTransform, aiDrawerTransform?.X ?? 0, 360, () =>
        {
            try
            {
                aiLayer.Visibility = Visibility.Collapsed;
                if (sharedSidebarDim != null) sharedSidebarDim.Visibility = Visibility.Collapsed;
            }
            catch { }
            EndSidebarClose();
        });
    }

    // 侧边栏底色 / 边框跟随应用明暗（RootGrid.ActualTheme），沿用与其它抽屉一致的材质。
    private void AiApplyChromeTheme()
    {
        if (aiDrawer == null) return;
        aiDrawer.Background = AiDrawerBg();
        aiDrawer.BorderBrush = AiDrawerBorder();
    }

    // 依据 activeConv.Messages 重建消息区；空白对话显示问候 / 未配置提示。也用于切换明暗后刷新气泡配色。
    private void AiRenderConversation()
    {
        if (aiChatPanel == null) return;
        aiChatPanel.Children.Clear();
        var msgs = activeConv?.Messages;
        if (msgs == null || msgs.Count == 0) { AddAiGreeting(); AiScrollToEnd(); return; }
        foreach (var m in msgs) AddAiMessage(m.Role, m.Display ?? m.Content);
        AiScrollToEnd();
    }

    private void AddAiGreeting()
    {
        if (AiIsConfigured)
            AddAiMessage("assistant", "你好，我是 AI 侧边助手。可以让我总结当前网页、翻译、解释选中内容或回答问题。");
        else
            AddAiMessage("system", "AI 助手尚未配置或已关闭。请在“设置 → AI 侧边助手”填写接口地址与 API 密钥（也可在首次使用向导中设置）。未填写地址或密钥时不会发起任何请求。");
    }

    private AiConversation EnsureActiveConversation()
    {
        if (activeConv != null) return activeConv;
        var prov = AiDefaultProvider();
        activeConv = new AiConversation
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = "",
            ProviderId = prov?.Id ?? "",
            Model = prov?.Models?.FirstOrDefault() ?? "",
            Messages = new List<AiMsg>(),
            CreatedAt = DateTime.Now,
            UpdatedAt = DateTime.Now
        };
        return activeConv;
    }

    private void AiNewConversation()
    {
        // 旧对话在每次成功收发后都已 Upsert 持久化；这里直接丢弃当前内存引用即可。
        activeConv = null;
        EnsureActiveConversation();
        AiSyncSelectors();
        if (aiChatPanel != null) aiChatPanel.Children.Clear();
        AddAiGreeting();
        aiInput?.Focus(FocusState.Programmatic);
    }

    // 把接口 / 模型选择器同步到当前对话（或默认接口）；同步期间抑制 SelectionChanged 回写，避免递归。
    private void AiSyncSelectors()
    {
        if (aiProviderBox == null || aiModelBox == null) return;
        aiSelectorsSyncing = true;
        try
        {
            var provs = AiChatStore.Providers;
            aiProviderBox.Items.Clear();
            foreach (var p in provs) aiProviderBox.Items.Add(p);

            var prov = AiChatStore.GetProvider(activeConv?.ProviderId ?? "") ?? AiDefaultProvider();
            if (prov == null)
            {
                aiModelBox.Items.Clear();
                if (activeConv != null) { activeConv.ProviderId = ""; activeConv.Model = ""; }
                return;
            }

            aiProviderBox.SelectedItem = prov;
            aiModelBox.Items.Clear();
            foreach (var m in prov.Models ?? new List<string>()) aiModelBox.Items.Add(m);

            string model = activeConv != null
                && !string.IsNullOrWhiteSpace(activeConv.Model)
                && (prov.Models?.Contains(activeConv.Model) ?? false)
                    ? activeConv.Model
                    : prov.Models?.FirstOrDefault() ?? "";
            if (!string.IsNullOrEmpty(model)) aiModelBox.SelectedItem = model;

            if (activeConv != null)
            {
                activeConv.ProviderId = prov.Id;
                activeConv.Model = model;
            }
        }
        finally { aiSelectorsSyncing = false; }
    }

    // 选择器改动后写回当前对话；只有已含消息的对话才落盘，避免空白对话污染历史列表。
    private void AiPersistActiveConv()
    {
        if (activeConv == null) return;
        if (activeConv.Messages == null || activeConv.Messages.Count == 0) return;
        activeConv.UpdatedAt = DateTime.Now;
        try { AiChatStore.UpsertConversation(activeConv); }
        catch (Exception ex) { AppLog.Write("AI", "保存对话失败：" + ex.Message); }
    }

    private void LoadConversation(AiConversation c)
    {
        activeConv = c;
        AiSyncSelectors();
        if (aiChatPanel != null) aiChatPanel.Children.Clear();
        var msgs = c?.Messages;
        if (msgs == null || msgs.Count == 0) AddAiGreeting();
        else foreach (var m in msgs) AddAiMessage(m.Role, m.Display ?? m.Content);
        AiScrollToEnd();
        aiInput?.Focus(FocusState.Programmatic);
    }

    private async Task ShowAiHistoryAsync()
    {
        var dlg = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = "历史对话（" + AiChatStore.Conversations.Count + "）",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Close
        };
        var host = new StackPanel { Spacing = 6 };
        var scroll = new ScrollViewer
        {
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = host
        };

        void Render()
        {
            host.Children.Clear();
            var convs = AiChatStore.Conversations.ToList();
            if (convs.Count == 0)
            {
                host.Children.Add(new TextBlock
                {
                    Text = "还没有归档的对话。发送一条消息后会自动保存到这里。",
                    Opacity = 0.6,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var c in convs)
            {
                var cap = c;
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(c.Title) ? "(未命名对话)" : c.Title,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                info.Children.Add(new TextBlock
                {
                    Text = c.UpdatedAt.ToString("yyyy-MM-dd HH:mm") + " · " + AiProviderName(c.ProviderId)
                         + " / " + (string.IsNullOrWhiteSpace(c.Model) ? "默认模型" : c.Model)
                         + " · " + (c.Messages?.Count ?? 0) + " 条消息",
                    Opacity = 0.6,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                });

                var open = new Button
                {
                    Content = info,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = AiAssistantBg(),
                    BorderBrush = AiDrawerBorder(),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 8, 10, 8)
                };
                open.Click += (_, _) => { LoadConversation(cap); dlg.Hide(); };

                var del = MakeAiIconButton("\uE738", "删除此对话");
                del.VerticalAlignment = VerticalAlignment.Top;
                del.Click += (_, _) =>
                {
                    try
                    {
                        AiChatStore.Conversations.RemoveAll(x => x.Id == cap.Id);
                        AiChatStore.PersistConversations();
                        if (activeConv != null && activeConv.Id == cap.Id)
                        {
                            activeConv = null;
                            EnsureActiveConversation();
                            AiSyncSelectors();
                            if (aiChatPanel != null) aiChatPanel.Children.Clear();
                            AddAiGreeting();
                        }
                        Render();
                    }
                    catch (Exception ex) { AppLog.Write("AI", "删除对话失败：" + ex.Message); }
                };

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                Grid.SetColumn(open, 0);
                Grid.SetColumn(del, 1);
                row.Children.Add(open);
                row.Children.Add(del);
                host.Children.Add(row);
            }
        }

        Render();
        dlg.Content = scroll;
        await dlg.ShowAsync();
    }

    // 统一的无边框图标按钮；fg 为 null 时跟随主题前景（中性的新建 / 历史），发送蓝、关闭红单独着色。
    private Button MakeAiIconButton(string glyph, string tooltip, Brush fg = null)
    {
        var b = new Button
        {
            Content = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 6, 8, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (fg != null) b.Foreground = fg;
        if (!string.IsNullOrEmpty(tooltip)) ToolTipService.SetToolTip(b, tooltip);
        return b;
    }

    private void AiScrollToEnd()
    {
        var sv = aiChatPanel?.Parent as ScrollViewer;
        sv?.ChangeView(null, sv.ScrollableHeight, null);
    }

    private void EnsureAiLayer()
    {
        aiChatPanel = new StackPanel { Spacing = 8, Padding = new Thickness(12) };
        var scroll = new ScrollViewer { Content = aiChatPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 2);

        var header = new Grid { Padding = new Thickness(12, 10, 8, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = "AI 侧边助手", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 0);

        // 新建 / 历史用中性色，关闭红、发送蓝，彼此区分且与其它中性图标不同色。
        var newBtn = MakeAiIconButton("\uE710", "新的对话");
        var histBtn = MakeAiIconButton("\uE81C", "历史对话");
        var closeBtn = MakeAiIconButton("\uE711", "关闭", new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0xE5, 0x48, 0x4D)));
        newBtn.Click += (_, _) => AiNewConversation();
        histBtn.Click += async (_, _) => await ShowAiHistoryAsync();
        closeBtn.Click += (_, _) => CloseAiSidebar();

        var headerBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        headerBtns.Children.Add(newBtn);
        headerBtns.Children.Add(histBtn);
        headerBtns.Children.Add(closeBtn);
        Grid.SetColumn(headerBtns, 1);
        header.Children.Add(title);
        header.Children.Add(headerBtns);
        Grid.SetRow(header, 0);

        // 每个对话独立选择“哪个接口的哪个模型”。
        aiProviderBox = new ComboBox
        {
            DisplayMemberPath = "Name",
            PlaceholderText = "选择接口",
            Margin = new Thickness(10, 0, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12
        };
        aiModelBox = new ComboBox
        {
            PlaceholderText = "选择模型",
            Margin = new Thickness(10, 0, 10, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            FontSize = 12
        };
        var selectorPanel = new StackPanel { Children = { aiProviderBox, aiModelBox } };
        Grid.SetRow(selectorPanel, 1);

        // 快捷动作：总结当前页 / 翻译选中 / 解释代码。一键抓取页面或选中内容并走统一发送通道。
        var quickBar = new Grid { Margin = new Thickness(10, 0, 10, 6) };
        quickBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        quickBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        quickBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var chipSum = new Button { Content = "总结本页", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 3, 0) };
        var chipTrans = new Button { Content = "翻译选中", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(3, 0, 3, 0) };
        var chipExplain = new Button { Content = "解释代码", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(3, 0, 0, 0) };
        Grid.SetColumn(chipSum, 0);
        Grid.SetColumn(chipTrans, 1);
        Grid.SetColumn(chipExplain, 2);
        chipSum.Click += (_, _) => _ = AiQuickActionAsync("summarize");
        chipTrans.Click += (_, _) => _ = AiQuickActionAsync("translate");
        chipExplain.Click += (_, _) => _ = AiQuickActionAsync("explain");
        quickBar.Children.Add(chipSum);
        quickBar.Children.Add(chipTrans);
        quickBar.Children.Add(chipExplain);
        selectorPanel.Children.Add(quickBar);

        aiInput = new TextBox { PlaceholderText = "向 AI 提问，Enter 发送…", Margin = new Thickness(10, 0, 4, 10) };
        var send = MakeAiIconButton("\uE724", "发送", new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x2F, 0x7B, 0xFF)));
        send.Margin = new Thickness(0, 0, 10, 10);
        send.VerticalAlignment = VerticalAlignment.Bottom;
        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(aiInput, 0);
        Grid.SetColumn(send, 1);
        inputGrid.Children.Add(aiInput);
        inputGrid.Children.Add(send);
        Grid.SetRow(inputGrid, 3);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(header);
        root.Children.Add(selectorPanel);
        root.Children.Add(scroll);
        root.Children.Add(inputGrid);

        // 与下载 / 历史抽屉共用统一材质；CEF 宿主会按抽屉宽度收窄，不会透出网页发灰。
        aiDrawerTransform = new TranslateTransform { X = 360 };
        aiDrawer = new Border
        {
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = AiDrawerBg(),
            BorderBrush = AiDrawerBorder(),
            BorderThickness = new Thickness(1, 0, 0, 0),
            RenderTransform = aiDrawerTransform,
            Child = WrapGlassContent(root, drawer: true)
        };

        // 覆盖在网页区域（RootGrid 第 3 行）右侧；层本身无背景，空白处点击穿透，不阻挡浏览。
        aiLayer = new Grid { Background = null, Visibility = Visibility.Collapsed };
        Grid.SetRow(aiLayer, 3);
        aiLayer.Children.Add(aiDrawer);
        RootGrid.Children.Add(aiLayer);

        send.Click += (_, _) => AiSend();
        aiInput.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; AiSend(); }
        };

        aiProviderBox.SelectionChanged += (_, _) =>
        {
            if (aiSelectorsSyncing) return;
            var prov = aiProviderBox.SelectedItem as AiProvider;
            if (prov == null) return;
            EnsureActiveConversation();
            activeConv.ProviderId = prov.Id;

            aiSelectorsSyncing = true;
            try
            {
                aiModelBox.Items.Clear();
                foreach (var m in prov.Models ?? new List<string>()) aiModelBox.Items.Add(m);
                var first = prov.Models?.FirstOrDefault() ?? "";
                if (!string.IsNullOrEmpty(first)) aiModelBox.SelectedItem = first;
                activeConv.Model = first;
            }
            finally { aiSelectorsSyncing = false; }

            AiPersistActiveConv();
        };

        aiModelBox.SelectionChanged += (_, _) =>
        {
            if (aiSelectorsSyncing) return;
            var model = aiModelBox.SelectedItem as string;
            if (model == null) return;
            EnsureActiveConversation();
            activeConv.Model = model;
            if (aiProviderBox.SelectedItem is AiProvider p) activeConv.ProviderId = p.Id;
            AiPersistActiveConv();
        };

        AiSyncSelectors();
    }

    private FrameworkElement AddAiMessage(string role, string text)
    {
        // 系统提示：居中、弱化、不使用气泡，与用户 / AI 消息区分开。
        if (role == "system")
        {
            var sys = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
                Opacity = 0.7,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(4, 2, 4, 6)
            };
            aiChatPanel.Children.Add(sys);
            AiScrollToEnd();
            return sys;
        }

        bool user = role == "user";
        Brush bg;
        Brush fg;
        HorizontalAlignment halign;
        if (user)
        {
            // 我的消息：品牌蓝底白字，靠右。
            bg = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x2F, 0x7B, 0xFF));
            fg = new SolidColorBrush(Microsoft.UI.Colors.White);
            halign = HorizontalAlignment.Right;
        }
        else
        {
            // AI 消息：抬升中性底色，明暗各自取不透明实底，靠左；与用户蓝色气泡明确区分。
            bg = AiAssistantBg();
            fg = AiAssistantFg();
            halign = HorizontalAlignment.Left;
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = halign,
            Background = bg
        };
        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = fg
        };
        border.Child = tb;
        aiChatPanel.Children.Add(border);
        AiScrollToEnd();
        return border;
    }

    private async void AiSend()
    {
        var q = aiInput.Text?.Trim();
        if (string.IsNullOrEmpty(q)) return;
        aiInput.Text = "";
        await AiSendPromptAsync(q, q, null);
    }

    // 快捷动作：总结当前页 / 翻译选中 / 解释代码。抓取上下文后走统一发送通道。
    private async Task AiQuickActionAsync(string kind)
    {
        if (aiLayer == null || aiLayer.Visibility != Visibility.Visible) ShowAiSidebar();

        Chaoguang.Desktop.Cef.CoreWebView2 core = null;
        try
        {
            var selectedItem = Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem;
            var tab = browserTabs.FirstOrDefault(t => t.Item == selectedItem);
            core = tab?.View?.CoreWebView2;
        }
        catch { }

        if (core == null)
        {
            AddAiMessage("system", "没有可用的网页内容，请先在浏览器中打开一个页面。");
            return;
        }

        if (kind == "summarize")
        {
            string pageText;
            try
            {
                var json = await core.ExecuteScriptAsync(
                    "(function(){ try { var t=(document.body&&document.body.innerText)||''; return t.slice(0,15000); } catch(e){ return ''; } })()");
                pageText = (JsonSerializer.Deserialize<string>(json) ?? "").Trim();
            }
            catch (Exception ex) { AddAiMessage("system", "读取网页内容失败：" + ex.Message); return; }

            if (string.IsNullOrWhiteSpace(pageText))
            {
                AddAiMessage("system", "没有读取到当前页正文（部分页面或 PDF 不支持）。可在网页选中文字后使用“翻译选中 / 解释代码”。");
                return;
            }

            string prompt = "请用简体中文总结下面这个网页的主要内容，分要点列出关键信息，保持客观准确；即使原文主要是外文，也用简体中文总结。\n\n网页正文：\n" + pageText;
            await AiSendPromptAsync("📄 总结当前页", prompt, "📄 总结当前页");
            return;
        }

        string selected;
        try
        {
            var json = await core.ExecuteScriptAsync(
                "(function(){ try { return window.getSelection ? window.getSelection().toString() : ''; } catch(e){ return ''; } })()");
            selected = (JsonSerializer.Deserialize<string>(json) ?? "").Trim();
        }
        catch (Exception ex) { AddAiMessage("system", "读取选中内容失败：" + ex.Message); return; }

        if (string.IsNullOrWhiteSpace(selected))
        {
            AddAiMessage("system", kind == "explain"
                ? "请先在网页上选中要解释的代码片段，再点“解释代码”。"
                : "请先在网页上选中要翻译的文字，再点“翻译选中”。");
            return;
        }

        if (kind == "explain")
        {
            string prompt = "请解释下面这段代码或技术内容：说明它的作用、关键逻辑或语法，必要时给出简短示例。若选中内容并非代码，也按其内容通俗解释。\n\n选中内容：\n" + selected;
            await AiSendPromptAsync("💻 解释选中代码", prompt, "💻 解释选中代码");
        }
        else
        {
            string prompt = "请把下面选中的文本翻译为简体中文；若原文主要是中文，则翻译为英文。只输出译文本身，不要解释、不要加引号或前缀，保持原意与语气。\n\n" + selected;
            await AiSendPromptAsync("🌐 翻译选中内容", prompt, "🌐 翻译选中内容");
        }
    }

    // 实际发送一轮对话。普通输入：bubbleText=userContent=输入文本、displayLabel=null；
    // 快捷动作：气泡与历史显示 displayLabel 短标签，发给模型并归档的是含上下文的 userContent。
    private async Task AiSendPromptAsync(string bubbleText, string userContent, string displayLabel)
    {
        var q = userContent?.Trim();
        if (string.IsNullOrEmpty(q)) return;
        if (!AiIsConfigured)
        {
            AddAiMessage("system", "尚未配置 AI 接口或密钥，助手未启用。请在“设置 → AI 侧边助手”填写接口地址与 API 密钥（或在首次使用向导中设置）；全部留空时不会发起任何请求。");
            return;
        }

        var conv = EnsureActiveConversation();
        var prov = AiChatStore.GetProvider(conv.ProviderId) ?? AiDefaultProvider();
        if (prov == null
            || string.IsNullOrWhiteSpace(prov.Endpoint)
            || string.IsNullOrWhiteSpace(prov.ApiKey)
            || string.IsNullOrWhiteSpace(conv.Model))
        {
            AddAiMessage("system", "当前对话选择的接口或模型不可用，请在顶部重新选择接口与模型，或到“设置 → AI 侧边助手”检查配置。");
            return;
        }

        if (string.IsNullOrWhiteSpace(conv.Title))
        {
            string titleSource = displayLabel ?? q;
            conv.Title = titleSource.Length > 24 ? titleSource.Substring(0, 24) + "…" : titleSource;
        }

        var userMsg = new AiMsg { Role = "user", Content = q, Display = displayLabel, At = DateTime.Now };

        // 请求快照 = 已成功的历史消息 + 本次新问题。只有成功返回后才把这一轮提交进 conv.Messages 并归档，
        // 这样请求失败不会在归档里留下“有问无答”的未应答轮次，也不会让连续两条 user 消息进入下一次请求。
        var requestMessages = conv.Messages
            .Concat(new[] { userMsg })
            .ToList();

        AddAiMessage("user", bubbleText);
        var thinking = AddAiMessage("assistant", "思考中…");
        try
        {
            string reply = await CallAiAsync(prov, conv.Model, requestMessages);
            aiChatPanel.Children.Remove(thinking);

            conv.Messages.Add(userMsg);
            conv.Messages.Add(new AiMsg { Role = "assistant", Content = reply, At = DateTime.Now });
            conv.UpdatedAt = DateTime.Now;
            AiChatStore.UpsertConversation(conv);

            AddAiMessage("assistant", reply);
        }
        catch (Exception ex)
        {
            aiChatPanel.Children.Remove(thinking);
            AddAiMessage("system", "请求失败：" + ex.Message);
        }
    }

    private async Task<string> CallAiAsync(AiProvider prov, string model, List<AiMsg> messages)
    {
        var baseUrl = (prov.Endpoint ?? "").Trim();
        string url = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl.TrimEnd('/') + "/chat/completions";

        var payload = new
        {
            model = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim(),
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            stream = false
        };
        string json = JsonSerializer.Serialize(payload);

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + (prov.ApiKey ?? ""));
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");

        using var resp = await AiHttp.SendAsync(req);
        string respText = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
        {
            return "接口返回 " + (int)resp.StatusCode + "：" + (respText.Length > 300 ? respText.Substring(0, 300) : respText);
        }
        using var doc = JsonDocument.Parse(respText);
        return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "(空回复)";
    }
}
