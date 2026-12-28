using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Chaoguang.Desktop.Cef;
using System.IO.Compression;
using System.Text.Json;
using Windows.Storage.Pickers;
using WinRT.Interop;
using QRCoder;

namespace Chaoguang.Desktop;

public sealed partial class MainWindow : Window
{
    private CoreWebView2Environment environment;
    public const string AppVersion = AppInfo.Version;
    private const string DefaultHomepage = "https://www.baidu.com/";
    private const string DefaultSearchUrl = "https://www.baidu.com/s?wd=";
    private readonly string appDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private readonly string profilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "WebView2");
    private readonly List<BrowserTab> browserTabs = new();
    private readonly List<BookmarkItem> bookmarks = new();
    private readonly List<string> bookmarkFolders = new();
    private readonly List<HistoryItem> history = new();
    private readonly List<string> searchQueries = new();
    private bool initializing;
    private bool extensionBarSeeded;
    private static readonly SemaphoreSlim builtInExtensionGate = new(1, 1);
    private const string BuiltInExtensionName = "万象星核 NovaBay";
    private const string BuiltInExtensionFolder = "NovaBay";
    private readonly HashSet<string> closingTabIds = new();
    private readonly HashSet<FrameworkElement> wiredTabCloseButtons = new();
    private readonly Stack<ClosedTabItem> closedTabs = new();
    private sealed class ClosedTabItem
    {
        public string Url { get; set; }
        public string Title { get; set; }
        public bool Pinned { get; set; }
    }
    private static readonly SemaphoreSlim dataWriteGate = new(1, 1);
    private bool addressEditing;
    private int zoomPercent = 100;
    private AppPreferences preferences = new();
    internal string CookiePolicy => preferences.CookiePolicy;
    internal bool HttpsUpgradeEnabled => preferences.HttpsUpgrade;
    // 状态条已按需求从界面移除；既有 Status.Text 赋值统一呈现为轻量 Toast，保证状态反馈可见且 UIA 可发现。
    private sealed class StatusNotifier
    {
        public string Text
        {
            get => "";
            set { if (!string.IsNullOrWhiteSpace(value)) MainWindow.Current?.ShowToast(value); }
        }
        public Visibility Visibility { get; set; }
    }
    private readonly StatusNotifier Status = new();
    private DispatcherTimer toastTimer;

    internal void ShowToast(string message)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                ToastText.Text = message;
                ToastBorder.Visibility = Visibility.Visible;
                try
                {
                    if (ToastTransform != null)
                    {
                        var sb = new Storyboard();
                        AddTimeline(sb, new DoubleAnimation
                        {
                            From = 12, To = 0,
                            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
                            EasingFunction = new BackEase { Amplitude = 0.45, EasingMode = EasingMode.EaseOut }
                        }, ToastTransform, "Y");
                        AddTimeline(sb, new DoubleAnimation
                        {
                            From = 0, To = 1,
                            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                            EnableDependentAnimation = true
                        }, ToastBorder, "Opacity");
                        sb.Begin();
                    }
                }
                catch { }
                if (toastTimer == null)
                {
                    toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    toastTimer.Tick += (_, _) =>
                    {
                        toastTimer.Stop();
                        try
                        {
                            var outBoard = new Storyboard();
                            if (ToastTransform != null)
                                AddTimeline(outBoard, new DoubleAnimation { From = 0, To = 8, Duration = new Duration(TimeSpan.FromMilliseconds(140)), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } }, ToastTransform, "Y");
                            AddTimeline(outBoard, new DoubleAnimation { From = 1, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(140)), EnableDependentAnimation = true }, ToastBorder, "Opacity");
                            outBoard.Completed += (_, _) => { ToastBorder.Visibility = Visibility.Collapsed; ToastBorder.Opacity = 1; };
                            outBoard.Begin();
                        }
                        catch { ToastBorder.Visibility = Visibility.Collapsed; ToastBorder.Opacity = 1; }
                    };
                }
                toastTimer.Stop();
                toastTimer.Start();
            });
        }
        catch { }
    }
    private string SearchUrl => preferences.SearchUrl;
    private ExtensionRecord NewTabOverrideRecord => preferences.NewTabMode == "extension"
        ? preferences.ExtensionRecords?.FirstOrDefault(record => record.Id == preferences.NewTabOverrideId && record.Enabled && !string.IsNullOrWhiteSpace(record.NewTabPage))
        : null;
    private const string BuiltinNewTabUrl = "https://cg.newtab/index.html";
    private string NewTabUrl => preferences.NewTabMode == "blank" ? "about:blank"
        : preferences.NewTabMode == "builtin" ? BuiltinNewTabUrl
        : NewTabOverrideRecord is ExtensionRecord record ? Cef.CefExtensionEngine.ToVirtualUrl(record.Id, record.NewTabPage)
        : preferences.Homepage;
    private string PreferencesPath => Path.Combine(appDataPath, "preferences.json");
    private string WebViewProfilePath => privateMode ? Path.Combine(appDataPath, "Private", GetHashCode().ToString("X")) : profilePath;
    public new static MainWindow Current { get; private set; }
    internal bool AllowGlobalUserScripts => preferences.AllowGlobalUserScripts;
    private sealed class BookmarkItem { public string Title { get; set; } public string Url { get; set; } public string Folder { get; set; } = ""; }
    private sealed class HistoryItem { public string Title { get; set; } public string Url { get; set; } public DateTime Visited { get; set; } }
    private sealed class ShortcutDefinition
    {
        public int Key { get; set; }
        public bool Ctrl { get; set; }
        public bool Shift { get; set; }
        public bool Alt { get; set; }
    }
    private sealed class AppPreferences
    {
        public string Homepage { get; set; } = DefaultHomepage;
        public string SearchUrl { get; set; } = DefaultSearchUrl;
        public int Theme { get; set; }
        public string Language { get; set; } = "zh-CN";
        public bool ShowTabs { get; set; } = true;
        public bool ShowStatus { get; set; } = true;
        public bool ShowBookmarks { get; set; } = false;
        public bool ShowHomeButton { get; set; } = false;
        public bool AllowGlobalUserScripts { get; set; } = true;
        // 扩展站点访问权限：extensionId -> click / current / all；允许的站点主域名单独记录。
        public Dictionary<string, string> ExtensionSiteAccess { get; set; } = new();
        public Dictionary<string, string> ExtensionAllowedHosts { get; set; } = new();
        public int FontSize { get; set; } = 1;
        public bool AdBlockEnabled { get; set; } = true;
        public List<string> AdBlockExceptions { get; set; } = new();
        public string CookiePolicy { get; set; } = "none";
        public bool ErrorReportUpload { get; set; } = true;
        public bool HelloForVault { get; set; } = true;
        public bool FindBarEnabled { get; set; } = true;
        public bool HttpsUpgrade { get; set; } = true;
        public bool SecureDns { get; set; } = false;
        public string DnsTemplate { get; set; } = "https://dns.alidns.com/dns-query";
        public bool ForceDark { get; set; } = false;
        public string ForceDarkMode { get; set; } = "always";
        public string ForceDarkStart { get; set; } = "19:00";
        public string ForceDarkEnd { get; set; } = "07:00";
        public bool PerSiteZoom { get; set; } = true;
        public string NewTabPage { get; set; } = "homepage";
        public Dictionary<string, double> SiteZoom { get; set; } = new();
        public bool AskDownloadLocation { get; set; } = true;
        public string DownloadFolder { get; set; } = "";
        public string UpdateSource { get; set; } = "gitcode";
        public string UpdateFrequency { get; set; } = "monthly";
        public DateTime? LastUpdateCheckUtc { get; set; }
        public string StartupMode { get; set; } = "homepage";
        public string NewTabMode { get; set; } = "homepage";
        public string NewTabOverrideId { get; set; }
        public bool WizardCompleted { get; set; }
        public List<string> PinnedExtensions { get; set; } = new();
        public List<ExtensionRecord> ExtensionRecords { get; set; } = new();
        public Dictionary<string, ShortcutDefinition> Shortcuts { get; set; } = new();
        public bool AiEnabled { get; set; } = false;
        public string AiEndpoint { get; set; } = "";
        public string AiApiKey { get; set; } = "";
        public string AiModel { get; set; } = "gpt-4o-mini";
        public int UsageLimitMinutes { get; set; }
    }
    private sealed class ExtensionRecord
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Version { get; set; }
        public string Folder { get; set; }
        public string NewTabPage { get; set; }
        public bool Enabled { get; set; } = true;
        public bool BuiltIn { get; set; }
    }
    private sealed class ExtensionManifestDetails
    {
        public string Description { get; set; }
        public string Version { get; set; }
        public string Incognito { get; set; }
        public string ServiceWorker { get; set; }
        public string BackgroundPage { get; set; }
        public string ManifestVersion { get; set; }
        public List<string> BackgroundScripts { get; } = new();
        public string OptionsPage { get; set; }
        public string PopupPage { get; set; }
        public string NewTabPage { get; set; }
        public string SidePanelPage { get; set; }
        public List<string> Permissions { get; } = new();
        public List<string> HostPermissions { get; } = new();
    }
    private static readonly Dictionary<string, string> FriendlyPermissionNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["alarms"] = "后台定时任务",
        ["bookmarks"] = "书签",
        ["clipboardWrite"] = "写入剪贴板",
        ["cookies"] = "Cookie",
        ["declarativeNetRequest"] = "网络请求拦截",
        ["declarativeNetRequestWithHostAccess"] = "站点网络请求拦截",
        ["downloads"] = "下载",
        ["favicon"] = "网站图标",
        ["history"] = "浏览历史",
        ["notifications"] = "通知",
        ["offscreen"] = "离屏文档",
        ["search"] = "搜索",
        ["scripting"] = "脚本注入",
        ["sidePanel"] = "侧边栏",
        ["storage"] = "本地存储",
        ["tabs"] = "标签页",
        ["topSites"] = "常用网站",
        ["unlimitedStorage"] = "无限制存储",
        ["userScripts"] = "用户脚本",
        ["webNavigation"] = "导航事件",
        ["webRequest"] = "网络请求"
    };
    private static readonly (string Id, string Name)[] ShortcutActions =
    {
        ("newTab", "新建标签页"), ("closeTab", "关闭标签页"), ("reopenTab", "恢复关闭的标签"),
        ("focusAddress", "聚焦地址栏"), ("bookmark", "收藏当前页"), ("history", "历史记录"),
        ("find", "网页查找"), ("downloads", "下载中心"), ("nextTab", "下一个标签"), ("prevTab", "上一个标签"),
        ("commandPalette", "命令面板")
    };
    private sealed class BrowserTab
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string Title { get; set; } = "新标签页";
        public string Url { get; set; } = "about:blank";
        public bool Pinned { get; set; }
        public bool Hibernated { get; set; }
        public bool IsLoading { get; set; }
        public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;
        public Microsoft.UI.Xaml.Controls.TabViewItem Item { get; set; }
        public Chaoguang.Desktop.Cef.CefWebView View { get; set; }
        public string ContainerId { get; set; }
        public string GroupId { get; set; }
        public CoreWebView2Environment Env { get; set; }
    }

    private Chaoguang.Desktop.Cef.CefWebView Browser =>
        (Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem)?.Tag as Chaoguang.Desktop.Cef.CefWebView;

    // 供 CEF IO 线程上的扩展 API 读取，避免跨线程访问 XAML 依赖属性。
    private volatile Chaoguang.Desktop.Cef.CefWebView activeCefView;

    private DispatcherTimer loadingProgressTimer;
    private DispatcherTimer loadingHideTimer;
    private double loadingProgressValue;
    private int loadingProgressToken;

    private void StartLoadingProgress()
    {
        loadingProgressToken++;
        loadingHideTimer?.Stop();
        loadingProgressValue = 0.06;
        UpdateLoadingProgressWidth();
        LoadingProgressTrack.Visibility = Visibility.Visible;
        if (loadingProgressTimer == null)
        {
            loadingProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
            loadingProgressTimer.Tick += (_, _) =>
            {
                loadingProgressValue = Math.Min(0.92, loadingProgressValue + Math.Max(0.015, (0.92 - loadingProgressValue) * 0.11));
                UpdateLoadingProgressWidth();
            };
        }
        loadingProgressTimer.Start();
    }

    private void UpdateLoadingProgressWidth()
    {
        double total = LoadingProgressTrack.ActualWidth;
        if (total <= 0) total = Math.Max(0, RootGrid.ActualWidth - 16);
        LoadingProgressFill.Width = Math.Max(0, Math.Min(total, total * loadingProgressValue));
    }

    private void FinishLoadingProgress(bool showComplete = true)
    {
        loadingProgressToken++;
        int token = loadingProgressToken;
        loadingProgressTimer?.Stop();
        if (!showComplete)
        {
            LoadingProgressTrack.Visibility = Visibility.Collapsed;
            LoadingProgressFill.Width = 0;
            return;
        }
        loadingProgressValue = 1;
        UpdateLoadingProgressWidth();
        loadingHideTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
        loadingHideTimer.Tick += (_, _) =>
        {
            loadingHideTimer.Stop();
            if (token != loadingProgressToken) return;
            LoadingProgressTrack.Visibility = Visibility.Collapsed;
            LoadingProgressFill.Width = 0;
        };
        loadingHideTimer.Start();
    }

    private void SyncLoadingProgress()
    {
        var activeTab = browserTabs.FirstOrDefault(t => IsActiveTab(t));
        if (activeTab?.IsLoading == true)
        {
            if (loadingProgressTimer?.IsEnabled != true || LoadingProgressTrack.Visibility != Visibility.Visible)
                StartLoadingProgress();
        }
        else if (loadingProgressTimer?.IsEnabled == true || LoadingProgressTrack.Visibility == Visibility.Visible)
            FinishLoadingProgress(false);
    }

    public MainWindow() : this(false, null) { }

    private readonly string detachedTabUrl;

    internal MainWindow(bool isPrivate, string detachedUrl = null)
    {
        privateMode = isPrivate;
        detachedTabUrl = detachedUrl;
        InitializeComponent();
        try
        {
            var logoUri = new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "favicon-set", "favicon-32x32.png"));
            TitleLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(logoUri);
            LoadingLogo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "favicon-set", "favicon-64x64.png")));
        } catch { }
        Title = isPrivate ? "晁光高速浏览器 Chaoguang High Speed Browser（隐私窗口）" : "晁光高速浏览器 Chaoguang High Speed Browser";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        // 提前应用已保存的主题，避免首帧按系统主题绘制后再切换造成的深色/浅色闪烁。
        LoadPreferences();
        SetAppTheme(preferences.Theme);
        ApplyOpaqueTitleBarChrome();
        ApplyPrivateModeChrome();
        DownloadManager.DownloadFinished += OnDownloadFinished;
        StartUsageTracking();
        Current = this;
        Address.Loaded += Address_Loaded;
        Address.TextChanged += Address_TextChanged;
        Address.GotFocus += (_, _) => { addressEditing = true; _ = RefreshSuggestionsAsync(); };
        Address.LostFocus += (_, _) => { addressEditing = false; _ = DelayedHideSuggestionsAsync(); };
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(MainWindow_KeyDown), true);
        Closed += (_, _) =>
        {
            StopUsageTracking();
            DownloadManager.DownloadFinished -= OnDownloadFinished;
            if (!privateMode)
            {
                SaveSession();
                CrashGuard.EndSessionClean();
            }
            foreach (var tab in browserTabs.ToList()) tab.View?.Close();
            CefExtensionRuntime.ActionStateChanged -= OnCefExtensionActionStateChanged;
            CefExtensionRuntime.NotificationRequested -= OnCefExtensionNotificationRequested;
            CefExtensionRuntime.NotificationCleared -= OnCefExtensionNotificationCleared;
            CefExtensionRuntime.OpenOptionsPageRequested -= OnCefExtensionOpenOptionsPageRequested;
            CefExtensionRuntime.StopBackgrounds();
            if (privateMode) { try { Directory.Delete(WebViewProfilePath, true); } catch { } }
        };
        var hibernationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Clamp(HibernationIdle.TotalSeconds / 10, 5, 30)) };
        hibernationTimer.Tick += (_, _) => HibernateIdleTabs();
        hibernationTimer.Start();
    }

    private readonly bool privateMode;
    private bool privateConfirmed;

    private async void Address_Loaded(object sender, RoutedEventArgs e)
    {
        Address.Loaded -= Address_Loaded;
        await InitializeBrowserAsync();
    }

    private async Task InitializeBrowserAsync()
    {
        if (initializing) return;
        initializing = true;
        try
        {
            Directory.CreateDirectory(WebViewProfilePath);
            Directory.CreateDirectory(appDataPath);
            if (!privateMode) ContainerStore.PurgeTemporaryOnStartup();
            LoadPreferences(); // 提前加载，以便把 HTTPS/DoH/深色等启动参数传给 WebView2
            var options = new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = !privateMode };
            try { var args = BuildBrowserArguments(); if (!string.IsNullOrWhiteSpace(args)) options.AdditionalBrowserArguments = args; } catch (Exception ex) { AppLog.Write("STARTUP", "启动参数构建失败：" + ex.Message); }
            AppLog.Write("STARTUP", "初始化独立 CEF 内核，配置目录：" + WebViewProfilePath);
            environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, WebViewProfilePath, options);
            AppLog.Write("STARTUP", "独立 CEF 内核已初始化");
            bool uncleanExit = !privateMode && CrashGuard.BeginSession();
            if (privateMode) { CreateTab(string.IsNullOrWhiteSpace(detachedTabUrl) ? NewTabUrl : detachedTabUrl); return; }
            await LoadBrowserDataAsync();
            ApplyPreferences();
            RefreshCefExtensionSnapshots();
            if (!preferences.WizardCompleted) await ShowSetupWizardAsync();
            bool recovered = false;
            if (uncleanExit) recovered = await PromptRecoverSessionAsync();
            if (!recovered && preferences.StartupMode == "restore") await RestoreSessionAsync();
            if (Tabs.TabItems.Count == 0) CreateTab(string.IsNullOrWhiteSpace(detachedTabUrl) ? preferences.Homepage : detachedTabUrl);
            RebuildTabStrip();
            ShowActiveTab(); // 尽早呈现 CEF 宿主并收起启动占位层，不等扩展后台与更新检查。
            CefExtensionRuntime.ActionStateChanged += OnCefExtensionActionStateChanged;
            CefExtensionRuntime.NotificationRequested += OnCefExtensionNotificationRequested;
            CefExtensionRuntime.NotificationCleared += OnCefExtensionNotificationCleared;
            CefExtensionRuntime.OpenOptionsPageRequested += OnCefExtensionOpenOptionsPageRequested;
            CefExtensionRuntime.PermissionRequestRequested += OnCefExtensionPermissionRequest;
            CefExtensionRuntime.StartBackgrounds();
            SaveSession();
            _ = RunAutomaticUpdateCheckAsync();
        }
        catch (Exception ex) { AppLog.Exception("STARTUP", ex); await ShowMessageAsync("浏览器初始化失败", ex.Message); }
    }

    private async Task RestoreSessionAsync()
    {
        string path = Path.Combine(appDataPath, "tab-session.json");
        if (!File.Exists(path)) return;
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            if (!document.RootElement.TryGetProperty("tabs", out var savedTabs) || savedTabs.ValueKind != JsonValueKind.Array) return;
            int selected = document.RootElement.TryGetProperty("selectedIndex", out var index) ? index.GetInt32() : 0;
            foreach (var saved in savedTabs.EnumerateArray())
            {
                string url = saved.TryGetProperty("url", out var address) ? address.GetString() : "about:blank";
                string title = saved.TryGetProperty("title", out var caption) ? caption.GetString() : "新标签页";
                bool pinned = saved.TryGetProperty("pinned", out var isPinned) && isPinned.GetBoolean();
                string groupId = saved.TryGetProperty("group", out var groupProp) ? groupProp.GetString() : null;
                var tab = CreateTab(url ?? "about:blank", false);
                tab.Title = string.IsNullOrWhiteSpace(title) ? "新标签页" : title;
                tab.Item.Header = tab.Title;
                tab.Pinned = pinned;
                tab.Item.IsClosable = !pinned;
                tab.GroupId = FindTabGroup(groupId)?.Id;
                ApplyTabGroupVisual(tab);
            }
            if (Tabs.TabItems.Count > 0) Tabs.SelectedIndex = Math.Clamp(selected, 0, Tabs.TabItems.Count - 1);
        }
        catch (Exception ex) { Status.Text = "恢复标签会话失败：" + ex.Message; }
    }

    private async Task<bool> PromptRecoverSessionAsync()
    {
        string path = Path.Combine(appDataPath, "tab-session.json");
        if (!File.Exists(path)) return false;
        var urls = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            if (document.RootElement.TryGetProperty("tabs", out var tabs) && tabs.ValueKind == JsonValueKind.Array)
                foreach (var tab in tabs.EnumerateArray())
                {
                    string url = tab.TryGetProperty("url", out var u) ? u.GetString() : null;
                    string title = tab.TryGetProperty("title", out var t) ? t.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(url)) urls.Add(string.IsNullOrWhiteSpace(title) ? url : title + " — " + url);
                }
        }
        catch { }
        if (urls.Count == 0) { try { File.Delete(path); } catch { } return false; }

        bool en = AppLanguage.Current == "en-US", tw = AppLanguage.Current == "zh-TW", ja = AppLanguage.Current == "ja-JP";
        string recoverTitle = en ? "Restore session" : tw ? "還原上次工作階段" : ja ? "前回のセッションを復元" : "恢复上次会话";
        string recoverBody = en ? "The browser did not close properly last time. Restore the previous tabs?"
            : tw ? "瀏覽器上次未正常關閉。是否還原之前開啟的分頁？"
            : ja ? "前回ブラウザが正常に終了しませんでした。以前のタブを復元しますか？"
            : "检测到浏览器上次未正常关闭。是否恢复之前打开的标签页？";
        string recoverPrimary = en ? "Restore tabs" : tw ? "還原之前的頁面" : ja ? "以前のページを復元" : "恢复之前的页面";
        string recoverClose = en ? "Open homepage" : tw ? "開啟首頁" : ja ? "ホームページを開く" : "打开主页";
        var panel = new StackPanel { Spacing = 8, MinWidth = 440 };
        panel.Children.Add(new TextBlock { Text = recoverBody, TextWrapping = TextWrapping.Wrap });
        var list = new StackPanel { Spacing = 2 };
        foreach (var item in urls.Take(8)) list.Children.Add(new TextBlock { Text = "• " + item, FontSize = 12, Opacity = 0.8, TextTrimming = TextTrimming.CharacterEllipsis });
        if (urls.Count > 8) list.Children.Add(new TextBlock { Text = en ? "… " + urls.Count + " tabs in total" : "… 共 " + urls.Count + " 个标签页", FontSize = 12, Opacity = 0.6 });
        panel.Children.Add(new ScrollViewer { Content = list, MaxHeight = 220 });
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = recoverTitle, Content = panel, PrimaryButtonText = recoverPrimary, CloseButtonText = recoverClose, DefaultButton = ContentDialogButton.Primary };
        bool restore = await dialog.ShowAsync() == ContentDialogResult.Primary;
        AppLog.Write("SESSION", restore ? "用户选择恢复上次页面" : "用户选择不恢复上次页面");
        if (restore)
        {
            await RestoreSessionAsync();
            return Tabs.TabItems.Count > 0;
        }
        try { File.Delete(path); } catch { }
        return false;
    }

    private async Task RunAutomaticUpdateCheckAsync()
    {
        try
        {
            if (privateMode) return;
            string frequency = preferences.UpdateFrequency;
            if (frequency == "never") return;
            TimeSpan interval = frequency switch
            {
                "startup" => TimeSpan.Zero,
                "daily" => TimeSpan.FromDays(1),
                "monthly" => TimeSpan.FromDays(30),
                "quarterly" => TimeSpan.FromDays(90),
                _ => TimeSpan.FromDays(30)
            };
            if (preferences.LastUpdateCheckUtc.HasValue && DateTime.UtcNow - preferences.LastUpdateCheckUtc.Value < interval) return;
            await Task.Delay(TimeSpan.FromSeconds(3));
            await CheckForUpdatesAsync(false);
        }
        catch (Exception ex) { AppLog.Write("UPDATE", "自动检查更新异常：" + ex.Message); }
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        Version current = UpdateService.ParseVersion(AppVersion);
        try
        {
            preferences.LastUpdateCheckUtc = DateTime.UtcNow;
            await SavePreferencesAsync();
            UpdateInfo info = await UpdateService.CheckAsync(preferences.UpdateSource, current);
            if (info == null || info.Version <= current)
            {
                if (manual) await ShowMessageAsync("检查更新", "当前已是最新版本 v" + AppVersion + "。");
                return;
            }
            string display = info.RawVersion?.TrimStart('v', 'V') ?? info.Version.ToString();
            string notes = string.IsNullOrWhiteSpace(info.Notes) ? "" : info.Notes.Trim();
            var updatePanel = new StackPanel { Spacing = 10, MinWidth = 460, MaxWidth = 520 };
            updatePanel.Children.Add(new TextBlock
            {
                Text = "您有更新的版本 v" + display + " 需要更新吗？",
                FontSize = 15,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            if (notes.Length > 0)
            {
                updatePanel.Children.Add(new TextBlock
                {
                    Text = "新功能日志（可向下滚动查看完整内容）",
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap
                });
                double notesMaxHeight = Math.Min(360, Math.Max(120, RootGrid.ActualHeight - 340));
                var notesBox = new Border
                {
                    Child = new ScrollViewer
                    {
                        Content = new TextBlock
                        {
                            Text = notes,
                            TextWrapping = TextWrapping.Wrap,
                            FontSize = 13,
                            LineHeight = 20
                        },
                        MaxHeight = notesMaxHeight,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                    },
                    Background = ResolveThemeBrush("ControlFillColorDefaultBrush",
                        new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 250, 250, 252))),
                    BorderBrush = ResolveThemeBrush("ControlStrokeColorDefaultBrush",
                        new SolidColorBrush(Microsoft.UI.Colors.LightGray)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8, 10, 8)
                };
                updatePanel.Children.Add(notesBox);
            }
            else
            {
                updatePanel.Children.Add(new TextBlock
                {
                    Text = "该版本暂未提供详细更新日志，可前往发布页查看。",
                    FontSize = 12,
                    Opacity = 0.75,
                    TextWrapping = TextWrapping.Wrap
                });
            }
            var dialog = MakeDialog("发现新版本", updatePanel, 560, 520,
                primaryText: "更新", closeText: "稍后", scrollable: false);
            dialog.DefaultButton = ContentDialogButton.Primary;
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) { AppLog.Write("UPDATE", "用户暂不更新 v" + display); return; }
            if (string.IsNullOrWhiteSpace(info.Url))
            {
                // Release 存在但没有附带可直接下载的安装包（例如仅源码或只有网页），引导到发布页。
                if (!string.IsNullOrWhiteSpace(info.Page))
                {
                    await ShowMessageAsync("发现新版本 v" + display, "该版本未提供可直接自动下载的安装包，已为您打开发布页面，请在网页中下载。");
                    try { CreateTab(info.Page); } catch { }
                }
                else
                {
                    await ShowMessageAsync("无法下载更新", "该版本没有可用的下载地址，请稍后再试，或前往项目发布页下载。");
                }
                return;
            }
            await DownloadAndInstallAsync(info);
        }
        catch (UpdateNotFoundException nf)
        {
            AppLog.Write("UPDATE", nf.Message);
            if (manual) await ShowMessageAsync("检查更新", nf.Message + "\n当前版本 v" + AppVersion + "。");
        }
        catch (Exception ex)
        {
            AppLog.Write("UPDATE", "检查更新失败：" + ex.Message);
            string sourceName = preferences.UpdateSource switch
            {
                "gitee" => "Gitee",
                "gitcode" => "GitCode",
                _ => "GitHub"
            };
            if (manual) await ShowMessageAsync("检查更新", "暂时无法连接" + sourceName + " 更新源（可能是网络问题、访问过于频繁被限流，或该仓库暂无公开 Release）。\n当前版本 v" + AppVersion + "。");
        }
    }

    private async Task DownloadAndInstallAsync(UpdateInfo info)
    {
        var progress = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0, Width = 380 };
        var label = new TextBlock { Text = "正在下载更新包…" };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(label); panel.Children.Add(progress);
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "正在下载更新", Content = panel };
        _ = dialog.ShowAsync();
        string package;
        try
        {
            var reporter = new Progress<double>(value => { progress.Value = value; label.Text = "正在下载更新包… " + (value * 100).ToString("F0") + "%"; });
            package = await UpdateService.DownloadAsync(info, reporter, CancellationToken.None);
        }
        catch (Exception ex)
        {
            dialog.Hide();
            AppLog.Write("UPDATE", "下载更新失败：" + ex.Message);
            await ShowMessageAsync("下载更新失败", ex.Message);
            return;
        }
        dialog.Hide();
        AppLog.Write("UPDATE", "更新包下载完成：" + package);
        if (UpdateService.IsAutoInstallable(package))
            await ShowUpdateCountdownAsync(package);
        else
            await ShowDownloadedPackageAsync(info, package);
    }

    /// <summary>非 exe/msi 包（如 zip 压缩包）无法静默安装：提示并打开所在文件夹，可选打开发布页，不退出浏览器。</summary>
    private async Task ShowDownloadedPackageAsync(UpdateInfo info, string package)
    {
        string folder = "";
        try { folder = System.IO.Path.GetDirectoryName(package); } catch { }
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock
        {
            Text = "更新包已下载完成。该文件不是可自动运行的 exe/msi 安装程序（可能是压缩包或其他格式），请打开所在文件夹，按发布页说明解压或覆盖更新。",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 440
        });
        panel.Children.Add(new TextBlock { Text = package, TextWrapping = TextWrapping.Wrap, MaxWidth = 440, Opacity = 0.8 });
        var dialog = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "更新包已就绪",
            Content = panel,
            PrimaryButtonText = "打开所在文件夹",
            CloseButtonText = "关闭",
            DefaultButton = ContentDialogButton.Primary
        };
        if (!string.IsNullOrWhiteSpace(info?.Page)) dialog.SecondaryButtonText = "打开发布页";

        var result = await dialog.ShowAsync();
        try
        {
            if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(folder))
            {
                var sf = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(folder);
                await Windows.System.Launcher.LaunchFolderAsync(sf);
            }
            else if (result == ContentDialogResult.Secondary && !string.IsNullOrWhiteSpace(info?.Page))
            {
                CreateTab(info.Page);
            }
        }
        catch (Exception ex) { AppLog.Write("UPDATE", "打开下载目录失败：" + ex.Message); }
    }

    private async Task ShowUpdateCountdownAsync(string package)
    {
        int seconds = 60;
        if (int.TryParse(Environment.GetEnvironmentVariable("CHAOGUANG_UPDATE_COUNTDOWN"), out int custom) && custom > 0) seconds = custom;
        int remaining = seconds;
        var label = new TextBlock { Text = "您已下载更新包，请提前保存好相关信息，系统将自动更新。", TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };
        var countdown = new TextBlock { Text = "系统将在 " + remaining + " 秒后自动更新并重启…", Opacity = 0.8 };
        var bar = new ProgressBar { Minimum = 0, Maximum = seconds, Value = seconds, Width = 380 };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(label); panel.Children.Add(countdown); panel.Children.Add(bar);
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "更新已就绪", Content = panel, PrimaryButtonText = "立即更新并重启", CloseButtonText = "稍后", DefaultButton = ContentDialogButton.Primary };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        bool installed = false;
        void Install()
        {
            if (installed) return;
            installed = true;
            timer.Stop();
            try
            {
                UpdateService.LaunchInstaller(package);
                AppLog.Write("UPDATE", "启动更新安装：" + package);
                if (!UpdateService.DryRun) Application.Current.Exit();
            }
            catch (Exception ex)
            {
                AppLog.Write("UPDATE", "启动更新安装失败：" + ex.Message);
                _ = ShowMessageAsync("更新安装失败", ex.Message);
            }
        }
        timer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining <= 0) { dialog.Hide(); Install(); return; }
            countdown.Text = "系统将在 " + remaining + " 秒后自动更新并重启…";
            bar.Value = remaining;
        };
        dialog.PrimaryButtonClick += (_, args) => { args.Cancel = true; dialog.Hide(); Install(); };
        dialog.Closed += (_, _) => timer.Stop();
        timer.Start();
        await dialog.ShowAsync();
    }

    private HyperlinkButton AboutLink(string text, string url)
    {
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(0) };
        link.Click += (_, _) =>
        {
            if (url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) _ = Windows.System.Launcher.LaunchUriAsync(new Uri(url));
            else CreateTab(url);
        };
        return link;
    }

    private static TextBlock AboutSection(string text) => new TextBlock { Text = text, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) };

    private static StackPanel AboutRow(string label, FrameworkElement value)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(value);
        return row;
    }

    private async Task ShowAboutAsync()
    {
        var root = new StackPanel { Spacing = 6, MinWidth = 480, Padding = new Thickness(4) };
        var logoBorder = new Border
        {
            Width = 84,
            Height = 84,
            CornerRadius = new CornerRadius(22),
            HorizontalAlignment = HorizontalAlignment.Center,
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = Windows.UI.Color.FromArgb(255, 47, 123, 255), Offset = 0 },
                    new GradientStop { Color = Windows.UI.Color.FromArgb(255, 23, 195, 178), Offset = 1 }
                }
            }
        };
        logoBorder.Child = new TextBlock { Text = "晁", FontSize = 40, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement logoElement = logoBorder;
        try
        {
            string logoPath = Path.Combine(AppContext.BaseDirectory, "favicon-set", "favicon-128x128.png");
            if (File.Exists(logoPath))
            {
                var logoBitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(logoPath, UriKind.Absolute));
                logoElement = new Image { Source = logoBitmap, Width = 88, Height = 88, HorizontalAlignment = HorizontalAlignment.Center };
            }
        }
        catch (Exception logoEx) { AppLog.Write("LOGO", "加载关于页 logo 失败：" + logoEx.Message); }
        root.Children.Add(logoElement);
        root.Children.Add(new TextBlock { Text = "晁光高速浏览器", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
        root.Children.Add(new TextBlock { Text = "Chaoguang High Speed Browser · 版本 v" + AppVersion + " · " + AppInfo.Codename, FontSize = 12, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
        root.Children.Add(new TextBlock { Text = "Copyright © Linwang", FontSize = 12, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
        root.Children.Add(AboutRow("主页：", AboutLink("blog.medicalstu.cn", "https://blog.medicalstu.cn")));
        root.Children.Add(AboutRow("联系我们：", AboutLink("3496646936@qq.com", "mailto:3496646936@qq.com")));
        root.Children.Add(AboutSection("代码仓库"));
        root.Children.Add(AboutLink("GitHub：xllgreen/Chaoguang-High-speed-Browser", "https://github.com/xllgreen/Chaoguang-High-speed-Browser"));
        root.Children.Add(AboutLink("Gitee：xll04/chaoguang-high-speed-browser", "https://gitee.com/xll04/chaoguang-high-speed-browser"));
        root.Children.Add(AboutLink("GitCode：XLL111/Chaoguang-High-speed-Browser", "https://gitcode.com/XLL111/Chaoguang-High-speed-Browser/releases"));
        root.Children.Add(AboutSection("特别支持"));
        root.Children.Add(AboutLink("Qoder — qoder.com", "https://qoder.com"));
        root.Children.Add(AboutLink("CodeBuddy — codebuddy.ai", "https://www.codebuddy.ai/"));
        root.Children.Add(AboutLink("华为开发者中心 — developer.huawei.com", "https://developer.huawei.com"));
        root.Children.Add(AboutLink("Microsoft Visual Studio — visualstudio.microsoft.com", "https://visualstudio.microsoft.com"));
        root.Children.Add(AboutSection("开源协议"));
        var ossLead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        ossLead.Children.Add(new TextBlock { Text = "本浏览器基于", VerticalAlignment = VerticalAlignment.Center });
        ossLead.Children.Add(AboutLink("Chromium", "https://www.chromium.org/"));
        ossLead.Children.Add(new TextBlock { Text = "开源项目及其他开源软件构建：", VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(ossLead);
        foreach (var item in new[] { "Chromium（浏览器内核，BSD 许可）", "CefSharp / Chromium Embedded Framework（BSD 许可）", "Windows App SDK / WinUI 3（MIT 许可）", ".NET 8（MIT 许可）", "QRCoder（MIT 许可）" })
            root.Children.Add(new TextBlock { Text = "• " + item, FontSize = 12, Opacity = 0.85 });
        var liquidGlassRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        liquidGlassRow.Children.Add(new TextBlock { Text = "• Liquid Glass（MIT 许可）：", FontSize = 12, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center });
        liquidGlassRow.Children.Add(AboutLink("https://github.com/bilalgursen/liquid-glass", "https://github.com/bilalgursen/liquid-glass"));
        root.Children.Add(liquidGlassRow);
        root.Children.Add(AboutSection("使用条款"));
        root.Children.Add(AboutLink("使用条款（TermsOfUse.html）", "https://blog.medicalstu.cn/TermsOfUse.html"));
        root.Children.Add(AboutSection("隐私条款"));
        root.Children.Add(AboutLink("隐私政策（PrivacyPolicy.html）", "https://blog.medicalstu.cn/PrivacyPolicy.html"));
        root.Children.Add(AboutSection("特别说明"));
        root.Children.Add(new TextBlock { Text = "本项目部分使用 AI 辅助开发。", FontSize = 12, Opacity = 0.85, TextWrapping = TextWrapping.Wrap });
        double aboutMaxHeight = Math.Min(600, Math.Max(240, RootGrid.ActualHeight - 200));
        var dialog = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "关于我们",
            Content = new ScrollViewer
            {
                Content = root,
                MaxHeight = aboutMaxHeight,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            },
            CloseButtonText = "关闭"
        };
        await dialog.ShowAsync();
    }

    private async Task ExportConfigurationAsync()
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "chaoguang-config", SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeChoices.Add("配置文件", new List<string> { ".json" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            var bundle = new
            {
                app = "晁光高速浏览器 Chaoguang High Speed Browser",
                appVersion = AppVersion,
                exportedAt = DateTime.Now,
                preferences,
                bookmarks,
                searchHistory = searchQueries,
                permissions = LoadPermissionRules()
            };
            await File.WriteAllTextAsync(file.Path, JsonSerializer.Serialize(bundle, new JsonSerializerOptions { WriteIndented = true }));
            AppLog.Write("CONFIG", "导出配置到 " + file.Path);
            Status.Text = "配置已导出：" + file.Path;
        }
        catch (Exception ex) { await ShowMessageAsync("导出配置失败", ex.Message); }
    }

    private async Task LoadBrowserDataAsync()
    {
        try
        {
            await DownloadManager.LoadAsync();
            UsageStatsStore.Initialize(Path.Combine(appDataPath, "usage-stats.json"));
            await LoadTabGroupsAsync();
            LoadPreferences();
            string bookmarkFile = Path.Combine(appDataPath, "bookmarks.json");
            string historyFile = Path.Combine(appDataPath, "history.json");
            if (File.Exists(bookmarkFile))
                bookmarks.AddRange((JsonSerializer.Deserialize<List<BookmarkItem>>(await File.ReadAllTextAsync(bookmarkFile)) ?? new()).Where(IsValidBookmark));
            await LoadBookmarkFoldersAsync();
            RefreshBookmarkBar();
            if (File.Exists(historyFile)) history.AddRange(JsonSerializer.Deserialize<List<HistoryItem>>(await File.ReadAllTextAsync(historyFile)) ?? new());
            string searchFile = Path.Combine(appDataPath, "search-history.json");
            if (File.Exists(searchFile)) searchQueries.AddRange((JsonSerializer.Deserialize<List<string>>(await File.ReadAllTextAsync(searchFile)) ?? new()).Where(q => !string.IsNullOrWhiteSpace(q)));
            string closedFile = Path.Combine(appDataPath, "closed-tabs.json");
            if (File.Exists(closedFile))
                foreach (var item in (JsonSerializer.Deserialize<List<ClosedTabItem>>(await File.ReadAllTextAsync(closedFile)) ?? new()).Take(20).Reverse())
                    if (item != null && (IsSafeWebUrl(item.Url) || IsExtensionUrl(item.Url) || item.Url == "about:blank")) closedTabs.Push(item);
        }
        catch (Exception ex) { Status.Text = "读取浏览器数据失败：" + ex.Message; }
    }

    private void LoadPreferences()
    {
        try
        {
            if (File.Exists(PreferencesPath))
            {
                preferences = JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(PreferencesPath)) ?? new AppPreferences();
                preferences.AiApiKey = SecretProtector.Unprotect(preferences.AiApiKey);
            }
            else
            {
                preferences = MigrateLegacyPreferences();
                preferences.AiApiKey = SecretProtector.Unprotect(preferences.AiApiKey);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("读取设置失败：" + ex);
            preferences = new AppPreferences();
        }
        preferences.Shortcuts ??= new Dictionary<string, ShortcutDefinition>();
        preferences.PinnedExtensions ??= new List<string>();
        foreach (var action in ShortcutActions)
            if (!preferences.Shortcuts.ContainsKey(action.Id)) preferences.Shortcuts[action.Id] = DefaultShortcut(action.Id);
        if (!IsSafeWebUrl(preferences.Homepage)) preferences.Homepage = DefaultHomepage;
        if (string.IsNullOrWhiteSpace(preferences.SearchUrl)) preferences.SearchUrl = DefaultSearchUrl;
        if (preferences.Theme < 0 || preferences.Theme > 2) preferences.Theme = 0;
        if (preferences.StartupMode != "restore") preferences.StartupMode = "homepage";
        if (preferences.NewTabMode != "blank" && preferences.NewTabMode != "extension" && preferences.NewTabMode != "builtin") preferences.NewTabMode = "homepage";
        preferences.SiteZoom ??= new Dictionary<string, double>();
        if (preferences.ForceDarkMode != "schedule") preferences.ForceDarkMode = "always";
        if (string.IsNullOrWhiteSpace(preferences.DnsTemplate)) preferences.DnsTemplate = "https://dns.alidns.com/dns-query";
        preferences.ExtensionRecords ??= new List<ExtensionRecord>();
        preferences.ExtensionSiteAccess ??= new Dictionary<string, string>();
        preferences.ExtensionAllowedHosts ??= new Dictionary<string, string>();
        foreach (var key in preferences.ExtensionSiteAccess.Keys.ToList())
            if (preferences.ExtensionSiteAccess[key] is not ("click" or "current" or "all"))
                preferences.ExtensionSiteAccess[key] = "all";
        if (preferences.DownloadFolder == null) preferences.DownloadFolder = "";
        if (preferences.FontSize < 0 || preferences.FontSize > 3) preferences.FontSize = 1;
        if (preferences.CookiePolicy != "all" && preferences.CookiePolicy != "thirdparty") preferences.CookiePolicy = "none";
        if (preferences.UpdateSource != "github" && preferences.UpdateSource != "gitee" && preferences.UpdateSource != "gitcode") preferences.UpdateSource = "gitcode";
        string[] frequencies = { "startup", "daily", "monthly", "quarterly", "never" };
        if (Array.IndexOf(frequencies, preferences.UpdateFrequency) < 0) preferences.UpdateFrequency = "monthly";
    }

    private AppPreferences MigrateLegacyPreferences()
    {
        var result = new AppPreferences();
        try
        {
            string settingsFile = Path.Combine(appDataPath, "settings.json");
            if (File.Exists(settingsFile))
            {
                var saved = JsonSerializer.Deserialize<string[]>(File.ReadAllText(settingsFile));
                if (saved?.Length > 0 && !string.IsNullOrWhiteSpace(saved[0])) result.SearchUrl = saved[0];
            }
            string themeFile = Path.Combine(appDataPath, "theme.json");
            if (File.Exists(themeFile))
            {
                var savedTheme = JsonSerializer.Deserialize<int[]>(File.ReadAllText(themeFile));
                if (savedTheme?.Length > 0) result.Theme = savedTheme[0];
            }
            string layoutFile = Path.Combine(appDataPath, "layout.json");
            if (File.Exists(layoutFile))
            {
                var shown = JsonSerializer.Deserialize<bool[]>(File.ReadAllText(layoutFile));
                if (shown?.Length >= 2) { result.ShowTabs = shown[0]; result.ShowStatus = shown[1]; }
                if (shown?.Length >= 3) result.ShowBookmarks = shown[2];
                result.WizardCompleted = true;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("迁移旧设置失败：" + ex); }
        return result;
    }

    private async Task SavePreferencesAsync()
    {
        try
        {
            RefreshCefExtensionSnapshots();
            Directory.CreateDirectory(appDataPath);
            await dataWriteGate.WaitAsync();
            try
            {
                string temporary = PreferencesPath + ".tmp";
                await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true }));
                if (File.Exists(PreferencesPath)) File.Replace(temporary, PreferencesPath, null); else File.Move(temporary, PreferencesPath);
            }
            finally { dataWriteGate.Release(); }
        }
        catch (Exception ex) { Status.Text = "保存设置失败：" + ex.Message; }
    }

    private void ApplyPreferences()
    {
        AppLanguage.Apply(preferences.Language);
        ApplyLocalizedUi();
        SetAppTheme(preferences.Theme);
        Tabs.Visibility = preferences.ShowTabs ? Visibility.Visible : Visibility.Collapsed;
        HomeButton.Visibility = preferences.ShowHomeButton ? Visibility.Visible : Visibility.Collapsed;
        // 按需求不再在地址栏下方显示页面状态行；保留字段与旧偏好以兼容配置，但始终折叠、不占布局空间。
        Status.Visibility = Visibility.Collapsed;
        UpdateBookmarkBarVisibility();
        UpdateZoomChipVisibility();
        DownloadManager.AskEachTime = preferences.AskDownloadLocation;
        DownloadManager.DefaultFolder = preferences.DownloadFolder;
        AdBlocker.Enabled = preferences.AdBlockEnabled;
        ErrorReporter.Enabled = preferences.ErrorReportUpload;
        ErrorReporter.Source = preferences.UpdateSource;
        ApplyFontSize();
        try { if (Browser?.CoreWebView2 != null) WriteNewTabHtml(); } catch { }
    }

    private void ApplyLocalizedUi()
    {
        try
        {
            TitleText.Text = AppLanguage.T("ui.brand");
            Address.PlaceholderText = AppLanguage.T("ui.address.placeholder");
            FindInput.PlaceholderText = AppLanguage.T("ui.find.placeholder");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackButton, AppLanguage.T("ui.back"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ForwardButton, AppLanguage.T("ui.forward"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RefreshButton, AppLanguage.T("ui.refresh"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(HomeButton, AppLanguage.T("ui.home"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SiteInfoButton, AppLanguage.T("ui.siteinfo"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AddressGoButton, AppLanguage.T("ui.go"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ZoomChip, AppLanguage.T("ui.zoom"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ExtensionsButton, AppLanguage.T("ui.extensions"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DownloadButton, AppLanguage.T("ui.downloads"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BookmarkButton, AppLanguage.T("ui.bookmark"));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(MoreButton, AppLanguage.T("ui.more"));
            ToolTipService.SetToolTip(BackButton, AppLanguage.T("ui.back") + " (Alt+←)");
            ToolTipService.SetToolTip(ForwardButton, AppLanguage.T("ui.forward") + " (Alt+→)");
            ToolTipService.SetToolTip(RefreshButton, AppLanguage.T("ui.refresh") + " (F5)");
            ToolTipService.SetToolTip(HomeButton, AppLanguage.T("ui.home"));
            ToolTipService.SetToolTip(SiteInfoButton, AppLanguage.T("ui.siteinfo"));
            ToolTipService.SetToolTip(AddressGoButton, AppLanguage.T("ui.go") + " (Enter)");
            ToolTipService.SetToolTip(ZoomChip, AppLanguage.T("ui.zoom"));
            ToolTipService.SetToolTip(ExtensionsButton, AppLanguage.T("ui.extensions"));
            ToolTipService.SetToolTip(DownloadButton, AppLanguage.T("ui.downloads"));
            ToolTipService.SetToolTip(BookmarkButton, AppLanguage.T("ui.bookmark"));
            ToolTipService.SetToolTip(MoreButton, AppLanguage.T("ui.more"));
        }
        catch { }
    }

    private static readonly double[] FontScalePixels = { 14, 16, 18, 20 };
    private void ApplyFontSize()
    {
        try
        {
            double px = FontScalePixels[Math.Clamp(preferences.FontSize, 0, FontScalePixels.Length - 1)];
            string script = "(function(){var s=document.getElementById('cg-font');if(!s){s=document.createElement('style');s.id='cg-font';(document.head||document.documentElement).appendChild(s);}s.textContent='html,body{font-size:" + px.ToString(System.Globalization.CultureInfo.InvariantCulture) + "px !important;}';})();";
            Browser?.CoreWebView2?.ExecuteScriptAsync(script);
        }
        catch { }
    }

    private void UpdateBookmarkBarVisibility()
    {
        BookmarkBarScroller.Visibility = preferences.ShowBookmarks && bookmarks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static ShortcutDefinition DefaultShortcut(string id) => id switch
    {
        "newTab" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.T, Ctrl = true },
        "closeTab" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.W, Ctrl = true },
        "reopenTab" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.T, Ctrl = true, Shift = true },
        "focusAddress" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.L, Ctrl = true },
        "bookmark" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.D, Ctrl = true },
        "history" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.H, Ctrl = true },
        "find" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.F, Ctrl = true },
        "downloads" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.J, Ctrl = true },
        "nextTab" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.Tab, Ctrl = true },
        "prevTab" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.Tab, Ctrl = true, Shift = true },
        "commandPalette" => new ShortcutDefinition { Key = (int)Windows.System.VirtualKey.K, Ctrl = true },
        _ => new ShortcutDefinition()
    };

    private ShortcutDefinition GetShortcut(string id) =>
        preferences.Shortcuts != null && preferences.Shortcuts.TryGetValue(id, out var def) && def.Key != 0 ? def : DefaultShortcut(id);

    private static string KeyName(int key)
    {
        var vk = (Windows.System.VirtualKey)key;
        if (vk >= Windows.System.VirtualKey.Number0 && vk <= Windows.System.VirtualKey.Number9) return ((int)vk - (int)Windows.System.VirtualKey.Number0).ToString();
        if (vk >= Windows.System.VirtualKey.A && vk <= Windows.System.VirtualKey.Z) return vk.ToString();
        if (vk >= Windows.System.VirtualKey.F1 && vk <= Windows.System.VirtualKey.F12) return vk.ToString();
        return vk switch
        {
            Windows.System.VirtualKey.Space => "Space",
            Windows.System.VirtualKey.Enter => "Enter",
            Windows.System.VirtualKey.Escape => "Esc",
            Windows.System.VirtualKey.Back => "Backspace",
            Windows.System.VirtualKey.Delete => "Delete",
            Windows.System.VirtualKey.Insert => "Insert",
            Windows.System.VirtualKey.Home => "Home",
            Windows.System.VirtualKey.End => "End",
            Windows.System.VirtualKey.PageUp => "PageUp",
            Windows.System.VirtualKey.PageDown => "PageDown",
            Windows.System.VirtualKey.Left => "Left",
            Windows.System.VirtualKey.Right => "Right",
            Windows.System.VirtualKey.Up => "Up",
            Windows.System.VirtualKey.Down => "Down",
            Windows.System.VirtualKey.Tab => "Tab",
            _ => vk.ToString()
        };
    }

    private static string FormatGesture(ShortcutDefinition def)
    {
        if (def == null || def.Key == 0) return "未设置";
        return (def.Ctrl ? "Ctrl+" : "") + (def.Alt ? "Alt+" : "") + (def.Shift ? "Shift+" : "") + KeyName(def.Key);
    }

    private async Task SaveListAsync<T>(string name, IEnumerable<T> values)
    {
        Directory.CreateDirectory(appDataPath);
        await dataWriteGate.WaitAsync();
        try
        {
            string path = Path.Combine(appDataPath, name), temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(values));
            if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
        }
        finally { dataWriteGate.Release(); }
    }

    private async void AddHistory(string title, string url)
    {
        if (privateMode) return;
        if (string.IsNullOrWhiteSpace(url) || url == "about:blank") return;
        history.Insert(0, new HistoryItem { Title = string.IsNullOrWhiteSpace(title) ? url : title, Url = url, Visited = DateTime.Now });
        if (history.Count > 800) history.RemoveRange(800, history.Count - 800);
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https") && !string.IsNullOrWhiteSpace(uri.Host))
            UsageStatsStore.RecordVisit(uri.Host);
        Cef.CefExtensionRuntime.FireHistoryVisited(url, title);
        await SaveListAsync("history.json", history);
    }

    private static readonly bool tracing = Environment.GetEnvironmentVariable("CHAOGUANG_TRACE") == "1";
    private static void Trace(string message)
    {
        if (!tracing) return;
        try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "chaoguang-trace.log"), DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + "\n"); } catch { }
    }

    private void MainWindow_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is Windows.System.VirtualKey.Control or Windows.System.VirtualKey.Shift or Windows.System.VirtualKey.Menu) return;
        bool control = IsKeyDown(Windows.System.VirtualKey.Control);
        bool shift = IsKeyDown(Windows.System.VirtualKey.Shift);
        bool alt = IsKeyDown(Windows.System.VirtualKey.Menu);
        Trace("keydown " + e.Key + " ctrl=" + control + " shift=" + shift + " alt=" + alt);
        foreach (var action in ShortcutActions)
        {
            var def = GetShortcut(action.Id);
            if (def.Key != 0 && def.Key == (int)e.Key && def.Ctrl == control && def.Shift == shift && def.Alt == alt)
            {
                e.Handled = true;
                InvokeShortcut(action.Id);
                return;
            }
        }
    }

    private static bool IsKeyDown(Windows.System.VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>CEF 网页 HWND 拥有键盘焦点时，由 CEF 键盘处理器转发浏览器级快捷键到主窗口。</summary>
    internal bool TryInvokeBrowserAccelerator(int key, bool ctrl, bool shift, bool alt)
    {
        if (!ctrl && !alt) return false;
        foreach (var action in ShortcutActions)
        {
            var def = GetShortcut(action.Id);
            if (def.Key == key && def.Ctrl == ctrl && def.Shift == shift && def.Alt == alt)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () => InvokeShortcut(action.Id));
                return true;
            }
        }
        return false;
    }

    private void InvokeShortcut(string id)
    {
        switch (id)
        {
            case "newTab": CreateTab(NewTabUrl); break;
            case "closeTab":
                if (Tabs.SelectedItem is Microsoft.UI.Xaml.Controls.TabViewItem selected)
                {
                    var tab = browserTabs.FirstOrDefault(item => item.Item == selected);
                    if (tab != null) RequestCloseTab(tab);
                }
                break;
            case "reopenTab": ReopenLastClosedTab(); break;
            case "focusAddress": Address.Focus(FocusState.Programmatic); Address.SelectAll(); break;
            case "bookmark": Bookmark_Click(null, null); break;
            case "history": History_Click(null, null); break;
            case "find": OpenFindDialog(); break;
            case "downloads": Downloads_Click(null, null); break;
            case "nextTab":
            case "prevTab":
                if (Tabs.TabItems.Count > 0)
                {
                    int step = id == "prevTab" ? -1 : 1;
                    Tabs.SelectedIndex = (Tabs.SelectedIndex + step + Tabs.TabItems.Count) % Tabs.TabItems.Count;
                }
                break;
            case "commandPalette": ShowCommandPalette(); break;
        }
    }

    private async void Bookmark_Click(object sender, RoutedEventArgs e)
    {
        string url = Browser?.CoreWebView2?.Source;
        if (string.IsNullOrWhiteSpace(url) || url == "about:blank") { Status.Text = "当前没有可收藏的网页。"; return; }
        string title = Browser.CoreWebView2.DocumentTitle;
        var existing = bookmarks.FirstOrDefault(item => item.Url == url);
        if (existing != null)
        {
            var result = await new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "收藏已存在", Content = existing.Title, PrimaryButtonText = "移除收藏", CloseButtonText = "保留" }.ShowAsync();
            if (result == ContentDialogResult.Primary) { bookmarks.Remove(existing); await SaveListAsync("bookmarks.json", bookmarks); RefreshBookmarkBar(); Status.Text = "已从收藏夹移除。"; }
            return;
        }
        var panel = new StackPanel { Spacing = 8 };
        var titleBox = new TextBox { Header = "名称", Text = string.IsNullOrWhiteSpace(title) ? url : title };
        var urlBox = new TextBox { Header = "网址", Text = url, IsReadOnly = true };
        var folderCombo = BuildBookmarkFolderCombo("");
        var newFolderBox = new TextBox { Header = "新文件夹名称（可用 / 表示多级）", PlaceholderText = "例如：工作/资料", Visibility = Visibility.Collapsed };
        int newFolderIndex = folderCombo.Items.Count - 1;
        folderCombo.SelectionChanged += (_, _) => newFolderBox.Visibility = folderCombo.SelectedIndex == newFolderIndex ? Visibility.Visible : Visibility.Collapsed;
        panel.Children.Add(titleBox); panel.Children.Add(urlBox); panel.Children.Add(folderCombo); panel.Children.Add(newFolderBox);
        var dialog = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "添加到收藏夹", Content = panel, PrimaryButtonText = "保存", CloseButtonText = "取消" };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(titleBox.Text)) { Status.Text = "收藏名称不能为空。"; return; }
        string folder = folderCombo.SelectedIndex == newFolderIndex
            ? NormalizeBookmarkFolder(newFolderBox.Text)
            : (folderCombo.SelectedIndex <= 0 ? "" : folderCombo.SelectedItem as string ?? "");
        if (folderCombo.SelectedIndex == newFolderIndex && string.IsNullOrWhiteSpace(folder)) { Status.Text = "请输入新文件夹名称。"; return; }
        bookmarks.Insert(0, new BookmarkItem { Title = titleBox.Text.Trim(), Url = url, Folder = folder });
        await SaveBookmarksAsync();
        Status.Text = "已添加到收藏夹。";
    }

    private async void ImportBookmarks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".html"); picker.FileTypeFilter.Add(".htm");
            picker.FileTypeFilter.Add(".txt"); picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync(); if (file == null) return;
            string content = await File.ReadAllTextAsync(file.Path);
            string ext = Path.GetExtension(file.Path).ToLowerInvariant();
            var imported = ext == ".html" || ext == ".htm"
                ? ParseNetscapeBookmarks(content)
                : ext == ".json"
                    ? JsonSerializer.Deserialize<List<BookmarkItem>>(content) ?? new()
                    : ParseLegacyBookmarks(content);
            int added = 0;
            foreach (var item in imported.Where(IsValidBookmark))
                if (!bookmarks.Any(old => old.Url == item.Url)) { bookmarks.Add(item); added++; }
            await SaveBookmarksAsync();
            Status.Text = "收藏导入完成，新增 " + added + " 条。";
        }
        catch (Exception ex) { await ShowMessageAsync("导入收藏失败", ex.Message); }
    }

    private static bool IsValidBookmark(BookmarkItem item) => item != null && !string.IsNullOrWhiteSpace(item.Title) && Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https");
    private static List<BookmarkItem> ParseLegacyBookmarks(string text)
    {
        var lines = text.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !int.TryParse(lines[0], out int count) || count < 0 || count > 10000 || lines.Length != 1 + count * 2) throw new InvalidDataException("收藏文件格式无效。");
        var result = new List<BookmarkItem>();
        for (int i = 0; i < count; i++) result.Add(new BookmarkItem { Title = lines[1 + i * 2], Url = lines[2 + i * 2] });
        if (result.Any(item => !IsValidBookmark(item))) throw new InvalidDataException("收藏文件包含无效网址或标题。");
        return result;
    }
    private async void ExportBookmarks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = "ChaoguangBookmarks" };
            picker.FileTypeChoices.Add("Chrome/Edge 书签 HTML", new List<string> { ".html" });
            picker.FileTypeChoices.Add("JSON", new List<string> { ".json" });
            picker.FileTypeChoices.Add("旧版 TXT", new List<string> { ".txt" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this)); var file = await picker.PickSaveFileAsync(); if (file == null) return;
            string ext = Path.GetExtension(file.Path).ToLowerInvariant();
            string output = ext == ".html" || ext == ".htm"
                ? BuildNetscapeBookmarks()
                : ext == ".txt"
                    ? bookmarks.Count + Environment.NewLine + string.Join(Environment.NewLine, bookmarks.SelectMany(item => new[] { item.Title, item.Url }))
                    : JsonSerializer.Serialize(bookmarks, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(file.Path, output); Status.Text = "收藏已导出。";
        }
        catch (Exception ex) { await ShowMessageAsync("导出收藏失败", ex.Message); }
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var recent = new MenuFlyoutItem { Text = "最近记录（打开侧边栏）" };
        recent.Click += (_, _) => ShowHistorySidebar();
        menu.Items.Add(recent);
        menu.Items.Add(new MenuFlyoutSeparator());
        var openFull = new MenuFlyoutItem { Text = "完整历史记录（新标签页）" };
        openFull.Click += (_, _) => OpenHistoryInNewTab();
        menu.Items.Add(openFull);
        var clear = new MenuFlyoutItem { Text = "清除历史记录" };
        clear.Click += async (_, _) => { history.Clear(); await SaveListAsync("history.json", history); Status.Text = "历史记录已清除。"; };
        menu.Items.Add(clear);
        DispatcherQueue.TryEnqueue(() => { try { menu.ShowAt(Tabs); } catch { } });
    }

    private async void OpenFindDialog()
    {
        if (preferences.FindBarEnabled) { ShowFindBar(); return; }
        var box = new TextBox { PlaceholderText = "输入页面内查找文本" };
        var info = new TextBlock { Opacity = 0.75, FontSize = 12 };
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(box); panel.Children.Add(info);
        var dialog = new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "在页面中查找", Content = panel, PrimaryButtonText = "下一个", SecondaryButtonText = "上一个", CloseButtonText = "关闭" };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        box.TextChanged += async (_, _) => { info.Text = await CountMatchesAsync(box.Text); };
        dialog.PrimaryButtonClick += async (_, args) => { args.Cancel = true; await RunFindAsync(box.Text, false); info.Text = await CountMatchesAsync(box.Text); };
        dialog.SecondaryButtonClick += async (_, args) => { args.Cancel = true; await RunFindAsync(box.Text, true); info.Text = await CountMatchesAsync(box.Text); };
        _ = await dialog.ShowAsync();
    }

    private async Task<string> CountMatchesAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Browser?.CoreWebView2 == null) return string.Empty;
        try
        {
            string value = JsonSerializer.Serialize(text);
            string script = "(function(){try{var t=" + value + ";if(!t)return 0;var s=(document.body?document.body.innerText:'');var n=0,i=0;while((i=s.indexOf(t,i))>=0){n++;i+=t.length;}return n;}catch(e){return -1;}})()";
            string result = await Browser.CoreWebView2.ExecuteScriptAsync(script);
            if (int.TryParse(result, out int count) && count >= 0) return "共 " + count + " 处匹配（跨域框架/PDF 内不计）";
        }
        catch { }
        return string.Empty;
    }

    private async Task RunFindAsync(string text, bool backwards)
    {
        if (string.IsNullOrWhiteSpace(text)) { Status.Text = "请输入查找内容。"; return; }
        try
        {
            string value = JsonSerializer.Serialize(text);
            string script = "window.find(" + value + ",false," + (backwards ? "true" : "false") + ",true,false,false,false)";
            string result = await Browser?.CoreWebView2?.ExecuteScriptAsync(script);
            Status.Text = result == "true" ? "已选中匹配文本。" : "未找到匹配内容。部分跨域框架和 PDF 无法查找。";
        }
        catch (Exception ex) { Status.Text = "页面内查找失败：" + ex.Message; }
    }

    private void Downloads_Click(object sender, RoutedEventArgs e)
    {
        ShowDownloadBubble(sender as FrameworkElement ?? DownloadButton);
    }

    private static FontIcon MenuIcon(string glyph) => new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 14 };

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, RoutedEventHandler action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = MenuIcon(glyph) };
            item.Click += action;
            menu.Items.Add(item);
        }
        Add("设置", "\uE713", (_, _) => ShowSettings());
        Add("命令面板（Ctrl+K）", "\uE721", (_, _) => ShowCommandPalette());
        Add("新建标签页", "\uE710", (_, _) => CreateTab(NewTabUrl));
        Add("复制当前链接", "\uE8C8", (_, _) => { if (!string.IsNullOrWhiteSpace(Browser?.CoreWebView2?.Source)) { var data = new Windows.ApplicationModel.DataTransfer.DataPackage(); data.SetText(Browser.CoreWebView2.Source); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data); Status.Text = "已复制当前链接。"; } });
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("下载", "\uE896", Downloads_Click);
        Add("历史记录", "\uE81C", History_Click);
        Add("收藏夹", "\uE8A4", (_, _) => ShowBookmarks());
        Add("网页查找", "\uE721", (_, _) => OpenFindDialog());
        Add("标签页搜索", "\uE71E", (_, _) => ShowTabSearch());
        Add("管理标签页组…", "\uE7C1", (_, _) => _ = ShowManageTabGroupsAsync());
        Add("静音 / 取消静音当前标签", "\uE74F", (_, _) => ToggleMuteCurrentTab());
        Add("画中画", "\uE714", PictureInPicture_Click);
        Add("休眠全部后台标签", "\uE708", (_, _) => HibernateAllBackgroundTabs());
        Add("唤醒全部已休眠标签", "\uE72C", (_, _) => WakeAllHibernatedTabs());
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("阅读模式", "\uE736", ReadingMode_Click);
        Add("翻译选中文本 / 朗读", "\uE775", (_, _) => _ = TranslateSelectionAsync());
        Add("网页截图", "\uE871", Screenshot_Click);
        Add("打印预览", "\uE8A5", PrintPreview_Click);
        Add("保存 PDF", "\uE74E", SavePdf_Click);
        Add("二维码", "\uE8FE", QrCode_Click);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("网页缩放…", "\uE8A3", (_, _) => ShowZoomFlyout());
        Add("放大", "\uE8A3", (_, _) => SetZoom(zoomPercent + 10));
        Add("缩小", "\uE71F", (_, _) => SetZoom(zoomPercent - 10));
        Add("重置缩放", "\uE71E", (_, _) => SetZoom(100));
        Add("全屏", "\uE740", (_, _) => ToggleBrowserFullscreen());
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("导入 CRX 扩展…", "\uE8B5", (_, _) => _ = ImportCrxAsync());
        Add("管理已安装扩展…", "\uE7B8", (_, _) => _ = ShowExtensionsAsync());
        Add("打开隐私窗口", "\uE727", (_, _) => CreatePrivateWindow());
        Add("隐私与站点数据", "\uE727", (_, _) => _ = ShowPrivacyDashboardAsync());
        Add("上网时长统计", "\uE9D9", (_, _) => _ = ShowUsageStatsAsync());
        Add("站点权限管理…", "\uE72E", (_, _) => _ = ShowPermissionManagerAsync());
        Add("AI 侧边助手", "\uE99A", (_, _) => ShowAiSidebar());
        Add("多线程下载（新建任务）", "\uE896", ParallelDownload_Click);
        Add("稍后读 / 本地知识库", "\uE8F1", (_, _) => _ = ShowReadLaterAsync());
        Add("整页截图", "\uE871", (_, _) => _ = FullPageScreenshotAsync());
        Add("截图标注 / OCR", "\uE70F", (_, _) => _ = AnnotateScreenshotAsync());
        menu.Items.Add(BuildSyncMenu());
        menu.Items.Add(BuildContainerMenu());
        var vaultAudit = new MenuFlyoutItem { Text = "验证器（TOTP）与安全审计…", Icon = MenuIcon("\uE72E") };
        vaultAudit.Click += (_, _) => _ = ShowTotpAuditAsync();
        menu.Items.Add(vaultAudit);
        var extras = new MenuFlyoutSubItem { Text = "更多工具", Icon = MenuIcon("\uE712") };
        var snap = new MenuFlyoutItem { Text = "网页快照（HTML）", Icon = MenuIcon("\uE71E") }; snap.Click += (_, _) => _ = SavePageSnapshotAsync();
        var pdf = new MenuFlyoutItem { Text = "导出当前页 PDF", Icon = MenuIcon("\uE74E") }; pdf.Click += (_, _) => _ = ExportCurrentPagePdfAsync();
        var qa = new MenuFlyoutItem { Text = "本地知识库问答…", Icon = MenuIcon("\uE99A") }; qa.Click += (_, _) => _ = ReadLaterAskAiAsync();
        var us = new MenuFlyoutItem { Text = "用户脚本与网址改写…", Icon = MenuIcon("\uE8A5") }; us.Click += (_, _) => _ = ShowUserscriptsAsync();
        extras.Items.Add(snap); extras.Items.Add(pdf); extras.Items.Add(qa); extras.Items.Add(us);
        menu.Items.Add(extras);
        if (browserTabs.Count > 1)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            foreach (var tab in browserTabs.Take(15))
            {
                var entry = new MenuFlyoutItem { Text = (tab.Hibernated ? "[已休眠] " : "") + tab.Title };
                entry.Click += (_, _) => { Tabs.SelectedItem = tab.Item; };
                menu.Items.Add(entry);
            }
        }
        menu.ShowAt((FrameworkElement)sender);
    }

    private bool zoomFlyoutOpen;

    private void UpdateZoomChipVisibility()
    {
        try
        {
            if (ZoomChip == null) return;
            ZoomLabel.Text = zoomPercent + "%";
            ZoomChip.Visibility = zoomPercent != 100 || zoomFlyoutOpen ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }

    private void ShowZoomFlyout()
    {
        try
        {
            zoomFlyoutOpen = true;
            ZoomChip.Visibility = Visibility.Visible;
            ZoomFlyout.ShowAt(ZoomChip);
        }
        catch { }
    }

    private void ZoomFlyout_Opened(object sender, object e) => zoomFlyoutOpen = true;
    private void ZoomFlyout_Closed(object sender, object e)
    {
        zoomFlyoutOpen = false;
        UpdateZoomChipVisibility();
    }

    private async void SetZoom(int percent)
    {
        zoomPercent = Math.Clamp(percent, 50, 200);
        UpdateZoomChipVisibility();
        if (Browser?.CoreWebView2 != null)
        {
            try
            {
                await Browser.CoreWebView2.ExecuteScriptAsync("document.body.style.zoom='" + (zoomPercent / 100.0).ToString(System.Globalization.CultureInfo.InvariantCulture) + "'");
                if (preferences.PerSiteZoom)
                {
                    string host = "";
                    try { host = new Uri(Browser.CoreWebView2.Source).Host; } catch { }
                    if (!string.IsNullOrEmpty(host))
                    {
                        if (zoomPercent == 100) preferences.SiteZoom.Remove(host);
                        else preferences.SiteZoom[host] = zoomPercent / 100.0;
                        await SavePreferencesAsync();
                    }
                }
            }
            catch (Exception ex) { Status.Text = "缩放失败：" + ex.Message; return; }
        }
        Status.Text = "网页缩放：" + zoomPercent + "%";
    }

    // 地址栏缩放芯片的三个入口；具体缩放与按站点记忆逻辑都在 SetZoom 中。
    private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(zoomPercent + 10);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(zoomPercent - 10);
    private void ZoomReset_Click(object sender, RoutedEventArgs e) => SetZoom(100);

    private async void SaveSession()
    {
        try
        {
            if (privateMode) return;
            await dataWriteGate.WaitAsync();
            try
            {
                var tabs = browserTabs.Select((tab, order) => new { url = tab.View?.CoreWebView2?.Source ?? tab.Url, title = tab.View?.CoreWebView2?.DocumentTitle ?? tab.Title, pinned = tab.Pinned, group = tab.GroupId, order }).ToArray();
                var payload = JsonSerializer.Serialize(new { tabs, selectedIndex = Tabs?.SelectedIndex ?? 0 });
                string path = Path.Combine(appDataPath, "tab-session.json");
                string temporary = path + ".tmp";
                await File.WriteAllTextAsync(temporary, payload);
                if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
            }
            finally { dataWriteGate.Release(); }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("保存会话失败：" + ex); }
    }

    // ================= 标签栏 UI Automation 与关闭一致性 =================
    private void Tabs_Loaded(object sender, RoutedEventArgs e) => ApplyTabAutomation();
    private void Tabs_SizeChanged(object sender, SizeChangedEventArgs e) => ApplyTabAutomation();

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root == null) yield break;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
        }
    }

    private static T FindVisualAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private void ApplyTabAutomation()
    {
        try
        {
            foreach (var button in FindVisualChildren<Button>(Tabs))
            {
                if (button.Name == "AddTabButton" || Microsoft.UI.Xaml.Automation.AutomationProperties.GetAutomationId(button) == "AddTabButton")
                {
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "AddTabButton");
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "添加新标签页");
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button, "新建标签页 (Ctrl+T)");
                    button.IsEnabled = Tabs.IsAddTabButtonVisible;
                    if (button.Visibility == Visibility.Collapsed) button.Visibility = Visibility.Visible;
                }
                else if (button.Name == "CloseButton")
                {
                    var item = FindVisualAncestor<Microsoft.UI.Xaml.Controls.TabViewItem>(button);
                    var tab = browserTabs.FirstOrDefault(entry => entry.Item == item);
                    if (tab == null) continue;
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, "CloseTabButton_" + tab.Id);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "关闭标签页：" + tab.Title);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(button, "关闭当前标签页 (Ctrl+W)");
                    button.IsEnabled = !tab.Pinned;
                    if (!tab.Pinned && button.Visibility == Visibility.Collapsed) button.Visibility = Visibility.Visible;
                    if (wiredTabCloseButtons.Add(button))
                        button.Click += (_, _) => RequestCloseTab(tab);
                }
            }
            for (int i = 0; i < Tabs.TabItems.Count; i++)
            {
                if (Tabs.ContainerFromIndex(i) is not Microsoft.UI.Xaml.Controls.TabViewItem item) continue;
                var tab = browserTabs.FirstOrDefault(entry => entry.Item == item);
                if (tab == null) continue;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "BrowserTab_" + tab.Id);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(item, tab.Title);
            }
        }
        catch (Exception ex) { Trace("ApplyTabAutomation: " + ex.Message); }
    }

    private void UpdateTabAutomation(BrowserTab tab)
    {
        try
        {
            if (tab?.Item == null) return;
            string name = tab.Hibernated ? "💤 " + tab.Title + " · 已休眠" : tab.Title;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab.Item, name);
            foreach (var button in FindVisualChildren<Button>(tab.Item))
            {
                if (button.Name != "CloseButton") continue;
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "关闭标签页：" + name);
                button.IsEnabled = !tab.Pinned;
            }
        }
        catch { }
    }

    private void AddTab_Click(Microsoft.UI.Xaml.Controls.TabView sender, object args) => CreateTab(NewTabUrl);
    // 与 Ctrl+W 共用 RequestCloseTab -> CloseTabAsync 同一条处理链。
    private void CloseTab_Click(Microsoft.UI.Xaml.Controls.TabView sender, Microsoft.UI.Xaml.Controls.TabViewTabCloseRequestedEventArgs args)
    {
        var tab = browserTabs.FirstOrDefault(item => item.Item == args.Tab);
        if (tab != null) RequestCloseTab(tab);
    }

    // 将标签拖出标签栏时分离为独立窗口，并保留原标签地址与隐私模式。
    private void Tabs_TabDroppedOutside(Microsoft.UI.Xaml.Controls.TabView sender,
        Microsoft.UI.Xaml.Controls.TabViewTabDroppedOutsideEventArgs args)
    {
        try
        {
            var tab = browserTabs.FirstOrDefault(item => ReferenceEquals(item.Item, args.Tab));
            if (tab == null || tab.Pinned) return;
            string url = tab.View?.CoreWebView2?.Source ?? tab.Url;
            if (string.IsNullOrWhiteSpace(url)) url = "about:blank";
            RequestCloseTab(tab);
            var window = new MainWindow(privateMode, url);
            window.Activate();
            ShowToast("已将标签分离到独立窗口。");
        }
        catch (Exception ex) { AppLog.Exception("TAB-DETACH", ex); }
    }
    private async Task CloseTabAsync(BrowserTab tab)
    {
        if (tab == null || tab.Pinned || !browserTabs.Contains(tab) || !closingTabIds.Add(tab.Id)) return;
        Trace("CloseTabAsync enter tab=" + tab.Id.Substring(0, 6) + " pinned=" + tab.Pinned);
        try
        {
            if (tab.View?.CoreWebView2 != null)
            {
                try
                {
                    bool hasBeforeUnload = await tab.View.CoreWebView2.ExecuteScriptAsync("Boolean(window.onbeforeunload || document.querySelector('[onbeforeunload]'))") == "true";
                    if (hasBeforeUnload)
                    {
                        var result = await new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "关闭此标签？", Content = "此网页可能有尚未保存的更改。", PrimaryButtonText = "关闭标签", CloseButtonText = "继续浏览" }.ShowAsync();
                        if (result != ContentDialogResult.Primary) return;
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("检查页面关闭提示失败：" + ex); }
            }
            RemoveTab(tab);
        }
        finally { closingTabIds.Remove(tab.Id); }
    }

    private BrowserTab CreateTab(string url, bool select = true, string containerId = null, CoreWebView2Environment envOverride = null)
    {
        var tab = new BrowserTab { Url = url, ContainerId = containerId, Env = envOverride };
        var view = new Chaoguang.Desktop.Cef.CefWebView();
        tab.View = view;
        tab.Item = new Microsoft.UI.Xaml.Controls.TabViewItem { Header = tab.Title, Tag = view, IsClosable = true };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(tab.Item, "BrowserTab_" + tab.Id);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab.Item, tab.Title);
        tab.Item.Loaded += (_, _) => ApplyTabAutomation();
        tab.Item.ContextFlyout = BuildTabMenu(tab);
        browserTabs.Add(tab);
        Tabs.TabItems.Add(tab.Item);
        if (select)
        {
            Tabs.SelectedItem = tab.Item;
            if (!string.IsNullOrWhiteSpace(url) && url != "about:blank") Address.Text = url;
        }
        ApplyTabAutomation();
        if (environment != null) _ = InitializeTabAsync(tab);
        SaveSession();
        return tab;
    }

    private async Task InitializeTabAsync(BrowserTab tab)
    {
        try
        {
            await tab.View.EnsureCoreWebView2Async(tab.Env ?? environment);
            tab.Hibernated = false;
            tab.LastActiveUtc = DateTime.UtcNow;
            var core = tab.View.CoreWebView2;
            // 先订阅导航事件，再进行可能 await 的扩展初始化，避免初始页面导航在订阅前完成而漏掉地址栏同步。
            // WinUI 启动时会把初始焦点落在地址栏，addressEditing 因此为 true；
            // 若此时把刷新条件完全交给 !addressEditing，启动主页导航完成后地址栏会一直停留在 about:blank。
            // 仅在用户确实编辑过地址（非空白/非 about:blank）时才保留其输入。
            core.SourceChanged += (_, _) => { tab.Url = core.Source; if ((Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem) == tab.Item && (!addressEditing || string.IsNullOrEmpty(Address.Text) || Address.Text == "about:blank")) Address.Text = tab.Url; SaveSession(); };
            core.DocumentTitleChanged += (_, _) => { Trace("title event tab=" + tab.Id.Substring(0, 6) + " title=" + core.DocumentTitle); tab.Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "加载中" : core.DocumentTitle; tab.Item.Header = (core.IsMuted ? "🔇 " : "") + tab.Title; UpdateTabAutomation(tab); SaveSession(); };
            core.NavigationCompleted += (_, args) => { tab.LastActiveUtc = DateTime.UtcNow; if ((Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem) == tab.Item) { Address.Text = core.Source; Status.Text = args.IsSuccess ? string.Empty : "页面加载失败" + (string.IsNullOrWhiteSpace(args.WebErrorStatus) ? "。" : "：" + args.WebErrorStatus); UpdateSiteInfo(core.Source); } if (args.IsSuccess) AddHistory(core.DocumentTitle, core.Source); tab.Item.Header = (core.IsMuted ? "🔇 " : "") + (tab.Title ?? "加载中"); var pendingAccess = ApplyAllExtensionSiteAccessAsync(); SaveSession(); };
            core.NavigationStarting += (_, _) => { if ((Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem) == tab.Item) Status.Text = "正在加载…"; };
            core.NewWindowRequested += (_, args) => { args.Handled = true; if (Uri.TryCreate(args.Uri, UriKind.Absolute, out var newUri) && (newUri.Scheme == "http" || newUri.Scheme == "https")) CreateTab(args.Uri); };
            core.NavigationStarting += (navigationSender, navigationArgs) =>
            {
                if (!IsSafeWebUrl(navigationArgs.Uri) && !IsExtensionUrl(navigationArgs.Uri) && navigationArgs.Uri != "about:blank")
                {
                    navigationArgs.Cancel = true;
                    ProtectionStats.Increment(ProtectionStats.Kind.Warning);
                    if (navigationArgs.IsUserInitiated) _ = ConfirmExternalNavigationAsync(navigationArgs.Uri);
                    else Status.Text = "已拦截非 HTTP/HTTPS 导航。";
                }
            };
            core.PermissionRequested += Core_PermissionRequested;
            Gestures_Attach(tab, core);
            core.ContainsFullScreenElementChanged += (_, _) => OnContainsFullScreenElementChanged(tab, core);
            WirePageFeatures(tab, core);
            core.ServerCertificateErrorDetected += (_, args) => { args.Action = CoreWebView2ServerCertificateErrorAction.Cancel; ProtectionStats.Increment(ProtectionStats.Kind.Warning); Status.Text = "证书验证失败，已阻止连接。"; };
            core.DownloadStarting += DownloadManager.Starting;
            // 先提交首页导航，内置 CRX 解包与扩展注册在其后执行，避免首页白等扩展初始化完成。
            if (tab.Url != "about:blank") core.Navigate(Uri.TryCreate(tab.Url, UriKind.Absolute, out var tabUri) && (tabUri.Scheme == "http" || tabUri.Scheme == "https" || tabUri.Scheme == "chrome-extension") ? tab.Url : Resolve(tab.Url));
            if (!privateMode && !extensionBarSeeded)
            {
                extensionBarSeeded = true;
                await EnsureBuiltInExtensionAsync(core);
                await RefreshExtensionUiAsync(core);
            }
            if ((Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem) == tab.Item &&
                (string.IsNullOrEmpty(Address.Text) || Address.Text == "about:blank") &&
                !string.IsNullOrWhiteSpace(core.Source) && core.Source != "about:blank")
                Address.Text = core.Source;
        }
        catch (Exception ex) { await ShowMessageAsync("标签初始化失败", ex.Message); }
    }

    private MenuFlyout BuildTabMenu(BrowserTab tab)
    {
        var menu = new MenuFlyout();
        var pin = new MenuFlyoutItem { Text = "固定标签" };
        pin.Click += (_, _) => { tab.Pinned = !tab.Pinned; tab.Item.IsClosable = !tab.Pinned; pin.Text = tab.Pinned ? "取消固定" : "固定标签"; UpdateTabAutomation(tab); SaveSession(); };
        var duplicate = new MenuFlyoutItem { Text = "复制标签" };
        duplicate.Click += (_, _) => CreateTab(tab.View?.CoreWebView2?.Source ?? tab.Url);
        var moveContainer = new MenuFlyoutSubItem { Text = "移动到容器", Icon = MenuIcon("\uE7C8") };
        var tabGroup = new MenuFlyoutSubItem { Text = "标签页组", Icon = MenuIcon("\uE7C1") };
        var closeRight = new MenuFlyoutItem { Text = "关闭右侧标签" };
        closeRight.Click += (_, _) => CloseRightTabs(tab);
        var reopen = new MenuFlyoutItem { Text = "重新打开已关闭标签" };
        reopen.Click += (_, _) => ReopenLastClosedTab();
        menu.Items.Add(pin); menu.Items.Add(duplicate); menu.Items.Add(moveContainer); menu.Items.Add(tabGroup); menu.Items.Add(closeRight); menu.Items.Add(reopen);
        menu.Opening += (_, _) =>
        {
            pin.Text = tab.Pinned ? "取消固定" : "固定标签";
            reopen.IsEnabled = closedTabs.Count > 0 || closedTabUrls.Count > 0;
            PopulateMoveToContainerSubmenu(moveContainer, tab);
            PopulateTabGroupSubmenu(tabGroup, tab);
        };
        return menu;
    }

    private readonly Stack<string> closedTabUrls = new();
    private void RequestCloseTab(BrowserTab tab) => _ = CloseTabAsync(tab);
    private void RemoveTab(BrowserTab tab)
    {
        Trace("RemoveTab enter url=" + (tab.View?.CoreWebView2?.Source ?? tab.Url) + " viewNull=" + (tab.View == null));
        closedTabs.Push(new ClosedTabItem { Url = tab.View?.CoreWebView2?.Source ?? tab.Url, Title = tab.Title, Pinned = tab.Pinned });
        while (closedTabs.Count > 20)
        {
            var kept = closedTabs.Take(20).ToArray();
            closedTabs.Clear();
            foreach (var value in kept.Reverse()) closedTabs.Push(value);
        }
        _ = SaveClosedTabsAsync();
        if (tab.View?.CoreWebView2 != null) tab.View.CoreWebView2.DownloadStarting -= DownloadManager.Starting;
        void CloseTabView() { tab.View?.Close(); Tabs.TabItems.Remove(tab.Item); browserTabs.Remove(tab); ApplyTabAutomation(); SaveSession(); if (Tabs.TabItems.Count == 0) CreateTab(NewTabUrl); }
        if (tab.View?.CoreWebView2 != null && DownloadManager.DeferClose(tab.View.CoreWebView2, CloseTabView)) return;
        CloseTabView();
    }

    private void CloseTab(Microsoft.UI.Xaml.Controls.TabViewItem item)
    {
        var tab = browserTabs.FirstOrDefault(x => x.Item == item);
        if (tab != null) RequestCloseTab(tab);
    }
    private void CloseRightTabs(BrowserTab tab)
    {
        int position = browserTabs.IndexOf(tab);
        if (position < 0) return;
        foreach (var other in browserTabs.Where(x => browserTabs.IndexOf(x) > position && !x.Pinned).ToList()) RemoveTab(other);
        SaveSession();
    }
    private async void ReopenLastClosedTab()
    {
        Trace("Reopen enter closedTabs=" + closedTabs.Count + " closedUrls=" + closedTabUrls.Count);
        string url = null;
        string title = "新标签页";
        bool pinned = false;
        if (closedTabs.Count > 0) { var item = closedTabs.Pop(); url = item.Url; title = item.Title; pinned = item.Pinned; }
        else if (closedTabUrls.Count > 0) url = closedTabUrls.Pop();
        Trace("Reopen picked url=" + url);
        if (url == null) return;
        var tab = CreateTab(url);
        tab.Title = title; tab.Item.Header = title; tab.Pinned = pinned; tab.Item.IsClosable = !pinned;
        await SaveClosedTabsAsync();
    }
    private async Task SaveClosedTabsAsync()
    {
        if (!privateMode) await SaveListAsync("closed-tabs.json", closedTabs);
    }
    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Trace("selection changed index=" + Tabs.SelectedIndex);
        if (rebuildingTabStrip) return;
        if (Tabs.SelectedItem is Microsoft.UI.Xaml.Controls.TabViewItem placeholderItem && !browserTabs.Any(t => ReferenceEquals(t.Item, placeholderItem)))
        {
            if (placeholderItem.Tag is TabGroupInfo placeholderGroup)
            {
                ExpandTabGroup(placeholderGroup.Id);
                var first = browserTabs.FirstOrDefault(t => t.GroupId == placeholderGroup.Id);
                if (first != null && Tabs.TabItems.Contains(first.Item)) Tabs.SelectedItem = first.Item;
                return;
            }
        }
        if (Tabs.SelectedItem is Microsoft.UI.Xaml.Controls.TabViewItem selectedItem)
        {
            var selectedTab = browserTabs.FirstOrDefault(tab => tab.Item == selectedItem);
            if (selectedTab != null)
            {
                if (selectedTab.Hibernated) ResumeTab(selectedTab);
                selectedTab.LastActiveUtc = DateTime.UtcNow;
            }
        }
        var active = Browser;
        if (active != null) Address.Text = active.CoreWebView2?.Source ?? browserTabs.FirstOrDefault(t => t.View == active)?.Url ?? "";
        UpdateSiteInfo(active?.CoreWebView2?.Source);
        ShowActiveTab();
        SyncLoadingProgress();
        _ = ApplyAllExtensionSiteAccessAsync();
        SaveSession();
    }

    private void ShowActiveTab()
    {
        activeCefView = Browser;
        ShowCefView(activeCefView);
    }

    // 后台标签离开当前页面至少 5 分钟才会自动休眠；测试环境变量也不能低于此下限。
    private static readonly TimeSpan HibernationMinIdle = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HibernationIdle = ResolveHibernationIdle();

    private static TimeSpan ResolveHibernationIdle()
    {
        string raw = Environment.GetEnvironmentVariable("CHAOGUANG_TAB_IDLE_SECONDS");
        if (int.TryParse(raw, out int seconds) && seconds > 0)
            return TimeSpan.FromSeconds(Math.Max(HibernationMinIdle.TotalSeconds, seconds));
        return HibernationMinIdle;
    }

    private void HibernateIdleTabs()
    {
        if (privateMode) return;
        foreach (var tab in browserTabs.ToList())
        {
            if (tab.Hibernated || tab.Pinned) continue;
            if (Tabs.SelectedItem is Microsoft.UI.Xaml.Controls.TabViewItem selected && selected == tab.Item) continue;
            if (DateTime.UtcNow - tab.LastActiveUtc < HibernationIdle) continue;
            HibernateTab(tab);
        }
    }

    private void HibernateTab(BrowserTab tab)
    {
        if (tab.View?.CoreWebView2 == null) return;
        if (DownloadManager.HasActive(tab.View.CoreWebView2)) { tab.LastActiveUtc = DateTime.UtcNow; return; }
        try
        {
            tab.Url = tab.View.CoreWebView2.Source ?? tab.Url;
            if (!string.IsNullOrWhiteSpace(tab.View.CoreWebView2.DocumentTitle)) tab.Title = tab.View.CoreWebView2.DocumentTitle;
            tab.View.CoreWebView2.DownloadStarting -= DownloadManager.Starting;
            tab.View.Close();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("休眠标签失败：" + ex); }
        tab.View = null;
        tab.Hibernated = true;
        tab.Item.Tag = null;
        tab.Item.Header = "💤 " + tab.Title + " · 已休眠";
        UpdateTabAutomation(tab);
        try { tab.Item.Opacity = 0.55; } catch { }
        SaveSession();
    }

    private void ResumeTab(BrowserTab tab)
    {
        if (!tab.Hibernated) return;
        try
        {
            var view = new Chaoguang.Desktop.Cef.CefWebView();
            tab.View = view;
            tab.Hibernated = false;
            tab.Item.Tag = view;
            tab.Item.Header = tab.Title;
            UpdateTabAutomation(tab);
            tab.LastActiveUtc = DateTime.UtcNow;
            FadeInTabItem(tab.Item);
            if (environment != null) _ = InitializeTabAsync(tab);
            SaveSession();
        }
        catch (Exception ex) { Status.Text = "恢复标签失败：" + ex.Message; }
    }

    // 手动“休眠全部后台标签”：跳过隐私窗口、当前选中、固定、已休眠以及有下载任务的标签。
    private void HibernateAllBackgroundTabs()
    {
        if (privateMode) { Status.Text = "隐私窗口不使用标签休眠。"; return; }
        var activeItem = Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem;
        int before = browserTabs.Count(t => t.Hibernated);
        foreach (var tab in browserTabs.ToList())
        {
            if (tab.Hibernated || tab.Pinned) continue;
            if (activeItem != null && tab.Item == activeItem) continue;
            HibernateTab(tab); // HibernateTab 内部会跳过无 WebView 或有活动下载的标签
        }
        int changed = browserTabs.Count(t => t.Hibernated) - before;
        Status.Text = changed > 0
            ? "已休眠 " + changed + " 个后台标签以释放内存（当前标签、固定标签与下载中的标签已跳过）。"
            : "没有可休眠的后台标签：当前标签、固定标签、下载中或已休眠的标签会被跳过。";
    }

    // 一键唤醒所有已休眠标签：逐个重建 WebView2，容器标签会沿用其原有隔离环境。
    private void WakeAllHibernatedTabs()
    {
        var hibernated = browserTabs.Where(t => t.Hibernated).ToList();
        if (hibernated.Count == 0) { Status.Text = "没有已休眠的标签。"; return; }
        int n = 0;
        foreach (var tab in hibernated)
        {
            try { ResumeTab(tab); n++; }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("唤醒标签失败：" + ex); }
        }
        Status.Text = "正在唤醒 " + n + " 个标签，页面将重新加载…";
    }

    // 唤醒时的标签头淡入反馈。WebView2 是原生控件，网页内容区无法做 XAML 透明动画，因此在标签头上表现。
    private static void FadeInTabItem(Microsoft.UI.Xaml.Controls.TabViewItem item)
    {
        if (item == null) return;
        try
        {
            item.Opacity = 0.45;
            var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0.45,
                To = 1.0,
                Duration = new Microsoft.UI.Xaml.Duration(TimeSpan.FromMilliseconds(420)),
                EnableDependentAnimation = true
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, item);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "Opacity");
            var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            sb.Children.Add(anim);
            sb.Begin();
        }
        catch
        {
            try { item.Opacity = 1.0; } catch { }
        }
    }

    private void RefreshBookmarkBar()
    {
        BookmarkBar.Children.Clear();
        if (bookmarks.Count > 0)
        {
            var manage = new Button { Content = "管理收藏", Padding = new Thickness(8, 2, 8, 2), FontSize = 11, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
            manage.Click += (_, _) => ShowBookmarks();
            BookmarkBar.Children.Add(manage);
        }
        Button MakeBarButton(string label, string tip, Action onClick, Action onRemove = null, FrameworkElement visualContent = null)
        {
            var button = new Button { Content = visualContent ?? (object)label, Padding = new Thickness(10, 4, 10, 4), FontSize = 12, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0) };
            var hoverBrush = ResolveThemeBrush("ControlFillColorSecondaryBrush", new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xE6, 0xEA, 0xF2)));
            button.PointerEntered += (_, _) => { try { if (button.IsEnabled) button.Background = hoverBrush; } catch { } };
            button.PointerExited += (_, _) => { try { button.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); } catch { } };
            ToolTipService.SetToolTip(button, tip);
            button.Click += (_, _) => onClick();
            if (onRemove != null)
            {
                var flyout = new MenuFlyout();
                var remove = new MenuFlyoutItem { Text = "从书签栏移除" };
                remove.Click += async (_, _) => { onRemove(); await SaveBookmarksAsync(); };
                flyout.Items.Add(remove);
                button.ContextFlyout = flyout;
            }
            return button;
        }
        foreach (var item in bookmarks.Where(b => string.IsNullOrWhiteSpace(NormalizeBookmarkFolder(b.Folder))).Take(40))
        {
            var initial = (item.Title ?? "").Trim();
            var initialChar = initial.Length > 0 ? initial[..1].ToUpperInvariant() : "?";
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(5),
                Background = ResolveThemeBrush("AccentFillColorDefaultBrush", new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x2F, 0x7B, 0xFF))),
                Child = new TextBlock { Text = initialChar, FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            });
            content.Children.Add(new TextBlock { Text = item.Title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            var barButton = MakeBarButton(item.Title, item.Url, () => CreateTab(item.Url), () => bookmarks.RemoveAll(b => b.Url == item.Url), content);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(barButton, item.Title);
            BookmarkBar.Children.Add(barButton);
        }
        foreach (var folder in BookmarkFolders().Take(16))
        {
            var items = bookmarks.Where(b => NormalizeBookmarkFolder(b.Folder) == folder).Take(40).ToList();
            var flyout = new MenuFlyout();
            foreach (var item in items)
            {
                var mi = new MenuFlyoutItem { Text = item.Title };
                ToolTipService.SetToolTip(mi, item.Url);
                mi.Click += (_, _) => CreateTab(item.Url);
                flyout.Items.Add(mi);
            }
            var folderName = folder.Split('/').Last();
            var folderContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            folderContent.Children.Add(MenuIcon("\uE8A7"));
            folderContent.Children.Add(new TextBlock { Text = folderName, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
            Button folderButton = null;
            folderButton = MakeBarButton(folderName, "文件夹：" + folder + "（" + items.Count + " 条）", () => flyout.ShowAt(folderButton), visualContent: folderContent);
            // 兼顾视觉去 emoji 化与既有 UIA 测试对书签栏文件夹名称的精确匹配。
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(folderButton, "📁 " + folderName);
            folderButton.ContextFlyout = flyout;
            BookmarkBar.Children.Add(folderButton);
        }
        // 没有收藏时整条收藏栏收回，不占用界面空间。
        UpdateBookmarkBarVisibility();
    }
    private static bool IsSafeWebUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https") && !string.IsNullOrWhiteSpace(uri.Host);

    private static bool IsExtensionUrl(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "chrome-extension";

    private static string NormalizeHomepage(string value)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0) return null;
        if (!value.Contains("://") && value.Contains('.') && !value.Any(char.IsWhiteSpace)) value = "https://" + value;
        return IsSafeWebUrl(value) ? value : null;
    }

    // ---------- 站点信息 / 字体 / Cookie / 广告拦截 / 密码自动填充 ----------
    private bool IsActiveTab(BrowserTab tab) => (Tabs.SelectedItem as Microsoft.UI.Xaml.Controls.TabViewItem) == tab.Item;

    private void ApplyFontSizeToCore(CoreWebView2 core)
    {
        if (core == null) return;
        try
        {
            double px = FontScalePixels[Math.Clamp(preferences.FontSize, 0, FontScalePixels.Length - 1)];
            string script = "(function(){var s=document.getElementById('cg-font');if(!s){s=document.createElement('style');s.id='cg-font';(document.head||document.documentElement).appendChild(s);}s.textContent='html,body{font-size:" + px.ToString(System.Globalization.CultureInfo.InvariantCulture) + "px !important;}';})();";
            _ = core.ExecuteScriptAsync(script);
        }
        catch { }
    }

    private void UpdateSiteInfo(string url)
    {
        try
        {
            string basic;
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https")
            {
                SiteInfoIcon.Glyph = "\uE72E"; // 锁
                SiteInfoIcon.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x2E, 0x7D, 0x32)); // 绿色
                basic = "安全连接（HTTPS）";
            }
            else if (Uri.TryCreate(url, UriKind.Absolute, out var httpUri) && httpUri.Scheme == "http")
            {
                SiteInfoIcon.Glyph = "\uE7BA"; // 警告
                SiteInfoIcon.Foreground = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xC6, 0x28, 0x28)); // 红色
                basic = "不安全连接（HTTP，未加密）";
            }
            else
            {
                SiteInfoIcon.Glyph = "\uE721"; // 搜索
                SiteInfoIcon.Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray);
                basic = "站点信息";
            }
            var tip = basic + "\n点击查看证书、权限与 Cookie 详情";
            ToolTipService.SetToolTip(SiteInfoButton, tip);
            ToolTipService.SetToolTip(SiteInfoIcon, tip);
            _ = EnrichSiteInfoTooltipAsync(url, basic);
        }
        catch { }
    }

    private static readonly Dictionary<string, (string Summary, DateTime At)> certificateCache = new(StringComparer.OrdinalIgnoreCase);

    private static async Task<string> GetCertificateInfoAsync(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "无法读取证书详情";
        lock (certificateCache)
            if (certificateCache.TryGetValue(host, out var cached) && DateTime.Now - cached.At < TimeSpan.FromMinutes(10))
                return cached.Summary;
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            var connect = client.ConnectAsync(host, 443);
            if (await Task.WhenAny(connect, Task.Delay(3000)) != connect)
            {
                // 超时后继续观察后台连接任务，避免 DNS 失败变成未观察异常写入崩溃日志。
                _ = connect.ContinueWith(t => { _ = t.Exception; }, TaskScheduler.Default);
                return "无法读取证书详情";
            }
            await connect;
            using var ssl = new System.Net.Security.SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(host);
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(ssl.RemoteCertificate);
            string issuer = cert.IssuerName.Name ?? "";
            int cn = issuer.IndexOf("CN=", StringComparison.OrdinalIgnoreCase);
            if (cn >= 0)
            {
                int end = issuer.IndexOf(',', cn + 3);
                issuer = end > cn ? issuer.Substring(cn + 3, end - cn - 3) : issuer.Substring(cn + 3);
            }
            string summary = "有效 · 颁发者 " + issuer + " · 有效期至 " + cert.NotAfter.ToString("yyyy-MM-dd");
            lock (certificateCache) certificateCache[host] = (summary, DateTime.Now);
            return summary;
        }
        catch { return "无法读取证书详情"; }
    }

    private async Task<string> BuildSiteInfoDetailsAsync(string url)
    {
        string cert = "不适用", permissions = "无站点规则", cookieText = "不适用";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
        {
            cert = uri.Scheme == "https" ? await GetCertificateInfoAsync(uri.Host) : "无证书（HTTP 未加密）";
            string origin = uri.Scheme + "://" + uri.Host + (uri.IsDefaultPort ? "" : ":" + uri.Port);
            var rules = LoadPermissionRules();
            var matched = rules.Where(pair => pair.Key.StartsWith(origin + "|", StringComparison.OrdinalIgnoreCase)).ToList();
            permissions = matched.Count == 0
                ? "无已保存规则（默认询问）"
                : string.Join("、", matched.Select(pair => TranslatePermissionKind(pair.Key.Substring(origin.Length + 1)) + (pair.Value ? "允许" : "拒绝")));
            try
            {
                var manager = Browser?.CoreWebView2?.CookieManager;
                if (manager != null)
                {
                    var cookies = await manager.GetCookiesAsync(url);
                    int count = cookies.Count(c =>
                    {
                        string domain = (c.Domain ?? "").TrimStart('.');
                        return !string.IsNullOrEmpty(domain) &&
                            (uri.Host.Equals(domain, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
                    });
                    cookieText = count + " 个";
                }
                else cookieText = "尚未加载";
            }
            catch { cookieText = "暂不可读"; }
        }
        return "证书：" + cert + "\n权限：" + permissions + "\nCookie：" + cookieText;
    }

    private async Task EnrichSiteInfoTooltipAsync(string url, string basic)
    {
        try
        {
            string details = await BuildSiteInfoDetailsAsync(url);
            if (Browser?.CoreWebView2?.Source != url) return;
            string tip = basic + "\n" + details + "\n点击查看详细信息";
            ToolTipService.SetToolTip(SiteInfoButton, tip);
            ToolTipService.SetToolTip(SiteInfoIcon, tip);
        }
        catch { }
    }

    private async void SiteInfo_Click(object sender, RoutedEventArgs e)
    {
        string url = Browser?.CoreWebView2?.Source ?? "";
        var panel = new StackPanel { Spacing = 6, MinWidth = 300 };
        void Row(string k, string v) { panel.Children.Add(new TextBlock { Text = k + "：" + v, TextWrapping = TextWrapping.Wrap }); }
        string details = await BuildSiteInfoDetailsAsync(url);
        foreach (var line in details.Split('\n')) panel.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap });
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
        {
            Row("主机", uri.Host);
            Row("协议", uri.Scheme.ToUpperInvariant());
            Row("已阻止广告", ProtectionStats.Ads.ToString());
            Row("已阻止跟踪器", ProtectionStats.Trackers.ToString());
        }
        else
        {
            panel.Children.Add(new TextBlock { Text = "当前标签页没有可显示的站点信息。", TextWrapping = TextWrapping.Wrap });
        }
        var flyout = new Flyout { Content = panel };
        flyout.ShowAt(SiteInfoButton);
    }

    private void ClearAllCookies(CoreWebView2 core)
    {
        try { core?.CookieManager?.DeleteAllCookies(); } catch { }
    }

    private const string PasswordAutofillScript = @"(function(){
  if(window.__cgPwdHooked) return; window.__cgPwdHooked=true;
  function findPw(){ return Array.prototype.slice.call(document.querySelectorAll('input[type=password]')); }
  function findUser(pw){ var form=pw.form||document; var inputs=Array.prototype.slice.call(form.querySelectorAll('input')); var idx=inputs.indexOf(pw); for(var i=idx-1;i>=0;i--){var el=inputs[i];var t=(el.type||'').toLowerCase();if(t==='text'||t==='email'||t==='tel') return el; if(el.name&&/user|email|login|account|phone|mobile/i.test(el.name)) return el;} return null; }
  function snapshot(){ try{ var pw=findPw()[0]; if(!pw||!pw.value)return; var u=findUser(pw); window.chrome.webview.postMessage(JSON.stringify({type:'cg-password-save',host:location.host,origin:location.origin,username:u?u.value:'',password:pw.value})); }catch(e){} }
  function hook(){ var pws=findPw(); pws.forEach(function(pw){ if(pw.__cgHooked)return; pw.__cgHooked=true; pw.addEventListener('change',snapshot); var f=pw.form; if(f&&!f.__cgHooked){ f.__cgHooked=true; f.addEventListener('submit',snapshot);} }); }
  window.__cgFill=function(list){ try{ var es=typeof list==='string'?JSON.parse(list):list; if(!es||!es.length)return 0; var pw=findPw()[0]; if(!pw)return 0; var u=findUser(pw); var e=es[0]; var n=0; if(u&&!u.value&&e.username){u.value=e.username;u.dispatchEvent(new Event('input',{bubbles:true}));u.dispatchEvent(new Event('change',{bubbles:true}));n++;} if(!pw.value&&e.password){pw.value=e.password;pw.dispatchEvent(new Event('input',{bubbles:true}));pw.dispatchEvent(new Event('change',{bubbles:true}));n++;} return n; }catch(err){return 0;} };
  hook(); document.addEventListener('DOMContentLoaded',hook); try{ new MutationObserver(hook).observe(document.documentElement,{childList:true,subtree:true}); }catch(e){}
})();";

    private void WirePasswordAutofill(CoreWebView2 core)
    {
        try
        {
            _ = core.AddScriptToExecuteOnDocumentCreatedAsync(PasswordAutofillScript);
            core.WebMessageReceived += (_, args) => HandlePasswordMessage(core, args);
        }
        catch (Exception ex) { AppLog.Write("VAULT", "注入密码脚本失败：" + ex.Message); }
    }

    private async void AutofillPasswordsAsync(CoreWebView2 core)
    {
        try
        {
            if (!PasswordVault.IsUnlocked) return;
            var matches = PasswordVault.MatchForUrl(core.Source);
            if (matches.Count == 0) return;
            var payload = JsonSerializer.Serialize(matches.Select(m => new { username = m.Username, password = m.Password }));
            await core.ExecuteScriptAsync("window.__cgFill && window.__cgFill(" + JsonSerializer.Serialize(payload) + ");");
        }
        catch { }
    }

    private async void HandlePasswordMessage(CoreWebView2 core, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            string json = args.TryGetWebMessageAsString();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type) || type.GetString() != "cg-password-save") return;
            string host = root.TryGetProperty("host", out var h) ? h.GetString() : "";
            string username = root.TryGetProperty("username", out var u) ? u.GetString() : "";
            string password = root.TryGetProperty("password", out var p) ? p.GetString() : "";
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrEmpty(password)) return;
            if (!PasswordVault.IsUnlocked) return; // 未解锁时不保存（无法加密）
            var existing = PasswordVault.GetEntries().Any(en => string.Equals(en.Site, host, StringComparison.OrdinalIgnoreCase) && en.Username == username && en.Password == password);
            if (existing) return;
            var dialog = new ContentDialog
            {
                XamlRoot = PageArea.XamlRoot,
                Title = "保存密码？",
                Content = new TextBlock { Text = "网站：" + host + "\n账号：" + (string.IsNullOrWhiteSpace(username) ? "（未填写）" : username) + "\n\n是否保存到密码管理器？", TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "保存",
                CloseButtonText = "不保存",
                DefaultButton = ContentDialogButton.Primary
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                PasswordVault.AddOrUpdate(new VaultEntry { Site = host, Username = username, Password = password });
                Status.Text = "密码已保存到密码管理器。";
            }
        }
        catch (Exception ex) { AppLog.Write("VAULT", "处理密码消息失败：" + ex.Message); }
    }

    private void WirePageFeatures(BrowserTab tab, CoreWebView2 core)
    {
        try { PrepareVirtualHost(core); } catch { }
        // 广告/跟踪拦截已在 CEF 请求处理链（CefResourceRequestHandler.OnBeforeResourceLoad）中执行。

        core.NavigationStarting += (_, args) =>
        {
            if (preferences.CookiePolicy == "all") ClearAllCookies(core);
            if (!args.Cancel)
            {
                tab.IsLoading = true;
                if (IsActiveTab(tab)) StartLoadingProgress();
            }
        };
        core.NavigationCompleted += (_, _) =>
        {
            tab.IsLoading = false;
            if (IsActiveTab(tab)) FinishLoadingProgress();
            ApplyFontSizeToCore(core);
            ApplyPageEnhancements(core);
            if (IsActiveTab(tab)) UpdateSiteInfo(core.Source);
            if (preferences.CookiePolicy == "all") ClearAllCookies(core);
            _ = Task.Run(async () => { try { await Task.Delay(200); DispatcherQueue.TryEnqueue(() => AutofillPasswordsAsync(core)); } catch { } });
        };
        core.SourceChanged += (_, _) => { if (IsActiveTab(tab)) UpdateSiteInfo(core.Source); };
        WirePasswordAutofill(core);
        // 已移除鼠标手势 / 超级拖拽注入：恢复 WebView2 原生右键菜单、中键自动滚动与 Ctrl+滚轮缩放。
        try { core.Settings.AreDefaultContextMenusEnabled = true; core.Settings.IsZoomControlEnabled = true; } catch { }
        try { AttachContextMenu(core); } catch { }
        try { AttachRegionCapture(core); } catch { }
        try { Containers_AttachTab(tab, core); } catch { }
        try { AttachUserscriptNavigation(core); } catch (Exception ex) { AppLog.Write("USERSCRIPT", "导航/脚本接线失败：" + ex.Message); }

        // 自定义元素隐藏规则（## / #@#）的文档级注入 + 元素点选回传。
        try
        {
            AdBlocker.UserExceptions = preferences.AdBlockExceptions ?? new List<string>();
            _ = AdBlocker.RegisterHidingScriptAsync(core);
            core.WebMessageReceived += (sender, args) =>
            {
                try
                {
                    var json = args.WebMessageAsJson;
                    if (string.IsNullOrEmpty(json) || json.IndexOf("__cgPick", StringComparison.Ordinal) < 0) return;
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("__cgPick", out var flag) ||
                        flag.ValueKind != System.Text.Json.JsonValueKind.True) return;
                    string ph = doc.RootElement.TryGetProperty("host", out var he) ? he.GetString() : "";
                    string sel = doc.RootElement.TryGetProperty("selector", out var se) ? se.GetString() : "";
                    string rule = AdBlocker.AddCosmeticRule(ph, sel);
                    if (rule == null)
                    {
                        Status.Text = "元素选择器：选择器为空、过长或含非法字符，未添加。";
                        return;
                    }
                    _ = sender.ExecuteScriptAsync(AdBlocker.BuildHidingBootstrap());
                    Status.Text = "已添加并应用元素屏蔽规则：" + rule + "（可在 隐私与站点数据 → 自定义规则 中管理）";
                }
                catch (Exception ex) { AppLog.Write("ADBLOCK", "元素选择器消息处理失败：" + ex.Message); }
            };
        }
        catch (Exception ex) { AppLog.Write("ADBLOCK", "注入元素隐藏脚本失败：" + ex.Message); }
    }

    private bool permissionDialogOpen;
    private static bool IsSensitivePermission(string kind)
    {
        if (string.IsNullOrEmpty(kind)) return true;
        return kind.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0 ||
               kind.IndexOf("Microphone", StringComparison.OrdinalIgnoreCase) >= 0 ||
               kind.IndexOf("MediaStream", StringComparison.OrdinalIgnoreCase) >= 0 ||
               kind.IndexOf("Geolocation", StringComparison.OrdinalIgnoreCase) >= 0 ||
               kind.IndexOf("Location", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private async void Core_PermissionRequested(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        args.State = CoreWebView2PermissionState.Deny;
        try
        {
            bool isHttps = Uri.TryCreate(args.Uri, UriKind.Absolute, out var requestUri) && requestUri.Scheme == "https";
            // 隐私窗口、非 HTTP(S) 页面，以及 HTTP 页面请求敏感权限时一律默认拒绝。
            if (privateMode || !IsSafeWebUrl(args.Uri) || (!isHttps && IsSensitivePermission(args.PermissionKind))) return;

            // 已“记住此网站的选择”：直接套用保存的决定，不再弹窗；
            string origin = "";
            try { origin = new Uri(args.Uri).GetLeftPart(UriPartial.Authority); } catch { }
            if (!string.IsNullOrEmpty(origin))
            {
                var rememberedRules = LoadPermissionRules();
                if (rememberedRules.TryGetValue(origin + "|" + args.PermissionKind, out bool rememberedAllow))
                {
                    args.State = rememberedAllow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                    return;
                }
            }

            // 已有一个权限弹窗在显示时不叠加第二个弹窗（保持上面的默认拒绝）。
            if (permissionDialogOpen) return;

            permissionDialogOpen = true;
            try
            {
                var remember = new CheckBox { Content = "记住此网站的选择" };
                var panel = new StackPanel { Spacing = 8 };
                panel.Children.Add(new TextBlock { Text = origin + " 请求权限：" + args.PermissionKind, TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(remember);
                var result = await new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "站点权限请求", Content = panel, PrimaryButtonText = "允许", SecondaryButtonText = "拒绝", CloseButtonText = "取消" }.ShowAsync();
                bool allow = result == ContentDialogResult.Primary;
                args.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                if (remember.IsChecked == true)
                {
                    var rules = LoadPermissionRules();
                    string key = origin + "|" + args.PermissionKind;
                    rules[key] = allow;
                    await SaveListAsync("permissions.json", rules.Select(pair => new PermissionRule { Key = pair.Key, Allow = pair.Value }));
                }
            }
            finally { permissionDialogOpen = false; }
        }
        catch (Exception ex) { Status.Text = "站点权限默认拒绝：" + ex.Message; }
        finally { deferral.Complete(); }
    }

    private sealed class PermissionRule { public string Key { get; set; } public bool Allow { get; set; } }
    private Dictionary<string, bool> LoadPermissionRules()
    {
        try
        {
            string path = Path.Combine(appDataPath, "permissions.json");
            var items = File.Exists(path) ? JsonSerializer.Deserialize<List<PermissionRule>>(File.ReadAllText(path)) : new();
            return items?.Where(item => item != null && !string.IsNullOrWhiteSpace(item.Key)).ToDictionary(item => item.Key, item => item.Allow) ?? new();
        }
        catch { return new(); }
    }

    // ================= 站点权限管理（摄像头 / 麦克风 / 通知等） =================
    private async Task ShowPermissionManagerAsync()
    {
        var listPanel = new StackPanel { Spacing = 8 };

        void Rebuild()
        {
            listPanel.Children.Clear();
            var rules = LoadPermissionRules();
            if (rules.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "还没有保存任何站点权限决定。网页请求摄像头、麦克风、通知等权限时，在弹窗里选择“允许/拒绝”并勾选“记住此网站的选择”，就会列在这里。",
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var kv in rules.OrderBy(p => p.Key))
            {
                string key = kv.Key;
                bool allow = kv.Value;
                int sep = key.LastIndexOf('|');
                string siteOrigin = sep > 0 ? key.Substring(0, sep) : key;
                string kind = sep > 0 ? key.Substring(sep + 1) : "";

                var title = new TextBlock
                {
                    Text = siteOrigin,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                var sub = new TextBlock
                {
                    Text = TranslatePermissionKind(kind) + " · " + (allow ? "允许" : "拒绝"),
                    Opacity = 0.8
                };
                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(title);
                info.Children.Add(sub);

                var toggle = new Button { Content = allow ? "改为拒绝" : "改为允许" };
                toggle.Click += async (_, _) =>
                {
                    var current = LoadPermissionRules();
                    current[key] = !allow;
                    await SaveListAsync("permissions.json", current.Select(p => new PermissionRule { Key = p.Key, Allow = p.Value }));
                    Rebuild();
                };

                var del = new Button { Content = "删除" };
                del.Click += async (_, _) =>
                {
                    var current = LoadPermissionRules();
                    current.Remove(key);
                    await SaveListAsync("permissions.json", current.Select(p => new PermissionRule { Key = p.Key, Allow = p.Value }));
                    Rebuild();
                };

                var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                btnRow.Children.Add(toggle);
                btnRow.Children.Add(del);

                var card = new StackPanel { Spacing = 4, Margin = new Thickness(0, 0, 0, 10) };
                card.Children.Add(info);
                card.Children.Add(btnRow);
                listPanel.Children.Add(card);
            }
        }

        Rebuild();

        var clearAll = new Button { Content = "清空全部规则" };
        clearAll.Click += async (_, _) =>
        {
            await SaveListAsync("permissions.json", new List<PermissionRule>());
            Rebuild();
        };

        var host = new StackPanel { Spacing = 8 };
        host.Children.Add(listPanel);
        host.Children.Add(clearAll);

        var dlg = new ContentDialog
        {
            XamlRoot = Tabs.XamlRoot,
            Title = "站点权限管理",
            Content = new ScrollViewer { Content = host, MaxHeight = 480, Width = 460 },
            PrimaryButtonText = "完成",
            DefaultButton = ContentDialogButton.Primary
        };
        await dlg.ShowAsync();
    }

    private static string TranslatePermissionKind(string kind) => kind switch
    {
        "Camera" => "摄像头",
        "Microphone" => "麦克风",
        "Notifications" => "通知",
        "Geolocation" => "位置信息",
        "OtherSensors" => "其他传感器",
        "ClipboardRead" => "读取剪贴板",
        "PersistentDataAccess" => "持久化数据访问",
        "WindowManagement" => "窗口管理",
        _ => string.IsNullOrWhiteSpace(kind) ? "权限" : kind
    };

    /// <summary>当前主机是否在“每站点放行”名单内（命中父域也视为放行）。</summary>
    private bool IsAdBlockException(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var list = preferences.AdBlockExceptions;
        if (list == null || list.Count == 0) return false;
        host = host.Trim().ToLowerInvariant();
        foreach (var raw in list)
        {
            var a = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (a.Length == 0) continue;
            if (host == a || host.EndsWith("." + a, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private async Task ConfirmExternalNavigationAsync(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || (uri.Scheme != "mailto" && uri.Scheme != "tel")) { Status.Text = "为安全起见，已阻止该外部协议。"; return; }
        var result = await new ContentDialog { XamlRoot = Tabs.XamlRoot, Title = "打开外部应用？", Content = uri.AbsoluteUri, PrimaryButtonText = "打开", CloseButtonText = "取消" }.ShowAsync();
        if (result == ContentDialogResult.Primary) await Windows.System.Launcher.LaunchUriAsync(uri);
    }

    private void Home_Click(object sender, RoutedEventArgs e) { if (Browser?.CoreWebView2 == null) return; Browser.CoreWebView2.Navigate(preferences.Homepage); }
    private void Back_Click(object sender, RoutedEventArgs e) { if (Browser?.CoreWebView2?.CanGoBack == true) Browser.CoreWebView2.GoBack(); }
    private void Forward_Click(object sender, RoutedEventArgs e) { if (Browser?.CoreWebView2?.CanGoForward == true) Browser.CoreWebView2.GoForward(); }
    private void Refresh_Click(object sender, RoutedEventArgs e) => Browser?.CoreWebView2?.Reload();


    private string Resolve(string input)
    {
        input = (input ?? "").Trim();
        if (input.Length == 0 || input == "about:blank") return "about:blank";
        if (IsExtensionUrl(input)) return input;
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")) return uri.AbsoluteUri;
        if (!input.Any(char.IsWhiteSpace) && !input.Contains("://") && (input.Contains('.') || input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) && Uri.TryCreate("https://" + input, UriKind.Absolute, out uri)) return uri.AbsoluteUri;
        return SearchUrl + Uri.EscapeDataString(input);
    }

    private void Go_Click(object sender, RoutedEventArgs e) => NavigateAddress();
    private void Settings_Click(object sender, RoutedEventArgs e) => ShowSettings();

    // 标题栏与整个窗口底色保持不透明，不出现透明条 / 左上角透出桌面的情况。
    private void ApplyOpaqueTitleBarChrome()
    {
        try
        {
            bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
            var chromeColor = dark
                ? Microsoft.UI.ColorHelper.FromArgb(255, 32, 32, 32)
                : Microsoft.UI.ColorHelper.FromArgb(255, 243, 243, 243);
            var titleBar = AppWindow.TitleBar;
            titleBar.BackgroundColor = chromeColor;
            titleBar.InactiveBackgroundColor = chromeColor;
            titleBar.ButtonBackgroundColor = chromeColor;
            titleBar.ButtonInactiveBackgroundColor = chromeColor;
            titleBar.ForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            titleBar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
            RootGrid.Background = new SolidColorBrush(chromeColor);
            if (LoadingPlaceholder != null)
                LoadingPlaceholder.Background = new SolidColorBrush(dark
                    ? Microsoft.UI.ColorHelper.FromArgb(255, 38, 42, 51)
                    : Microsoft.UI.ColorHelper.FromArgb(255, 243, 245, 248));
        }
        catch (Exception ex) { Trace("标题栏配色不可用：" + ex.Message); }
    }

    internal void HideLoadingPlaceholder()
    {
        try { if (LoadingPlaceholder != null) LoadingPlaceholder.Visibility = Visibility.Collapsed; } catch { }
    }

    private void SetAppTheme(int theme)
    {
        var requested = theme == 1 ? Microsoft.UI.Xaml.ElementTheme.Light : theme == 2 ? Microsoft.UI.Xaml.ElementTheme.Dark : Microsoft.UI.Xaml.ElementTheme.Default;
        var visual = Tabs.XamlRoot?.Content as FrameworkElement;
        if (visual != null) visual.RequestedTheme = requested;
        ApplyOpaqueTitleBarChrome();
    }

    private void ShowSettings()
    {
        var homepage = new TextBox { Header = "主页地址（启动、新标签页使用）", Text = preferences.Homepage, PlaceholderText = DefaultHomepage };
        var homepageStatus = new TextBlock { Opacity = 0.7, FontSize = 12 };
        var homepageButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var saveHomepage = new Button { Content = "保存主页" };
        saveHomepage.Click += async (_, _) =>
        {
            var value = NormalizeHomepage(homepage.Text);
            if (value == null) { homepageStatus.Text = "请输入有效的网址，例如 https://www.baidu.com/（可省略 https://）。"; return; }
            homepage.Text = value; preferences.Homepage = value;
            await SavePreferencesAsync();
            homepageStatus.Text = "主页已保存，将在启动和新标签页中生效。";
        };
        var currentHomepage = new Button { Content = "使用当前页" };
        currentHomepage.Click += async (_, _) =>
        {
            var url = Browser?.CoreWebView2?.Source;
            if (!IsSafeWebUrl(url)) { homepageStatus.Text = "当前页面不是可设为主页的网页。"; return; }
            homepage.Text = url; preferences.Homepage = url;
            await SavePreferencesAsync();
            homepageStatus.Text = "已将当前页设为主页。";
        };
        var defaultHomepage = new Button { Content = "恢复默认" };
        defaultHomepage.Click += async (_, _) =>
        {
            homepage.Text = preferences.Homepage = DefaultHomepage;
            await SavePreferencesAsync();
            homepageStatus.Text = "已恢复默认主页。";
        };
        homepageButtons.Children.Add(saveHomepage); homepageButtons.Children.Add(currentHomepage); homepageButtons.Children.Add(defaultHomepage);

        string[] searchPrefixes = { "https://www.baidu.com/s?wd=", "https://cn.bing.com/search?q=", "https://www.google.com/search?q=", "https://www.sogou.com/web?query=", "https://www.so.com/s?q=" };
        string[] searchNames = { "百度", "必应", "谷歌", "搜狗", "360" };
        int searchIndex = Math.Max(0, Array.FindIndex(searchPrefixes, prefix => SearchUrl.Contains(prefix.Replace("https://", "").Split('/')[0])));
        var search = new ComboBox { Header = "默认搜索引擎", ItemsSource = searchNames, SelectedIndex = searchIndex };
        search.SelectionChanged += async (_, _) => { preferences.SearchUrl = searchPrefixes[Math.Max(0, search.SelectedIndex)]; await SavePreferencesAsync(); };

        var theme = new ComboBox { Header = "应用主题", ItemsSource = new[] { "跟随系统", "浅色", "深色" }, SelectedIndex = Math.Clamp(preferences.Theme, 0, 2) };
        theme.SelectionChanged += async (_, _) => { preferences.Theme = theme.SelectedIndex; SetAppTheme(theme.SelectedIndex); await SavePreferencesAsync(); };

        var language = new ComboBox { Header = AppLanguage.T("settings.language"), ItemsSource = AppLanguage.DisplayNames, SelectedIndex = AppLanguage.IndexOf(preferences.Language), HorizontalAlignment = HorizontalAlignment.Stretch };
        var languageHint = new TextBlock { Text = AppLanguage.T("settings.language.hint"), FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        language.SelectionChanged += async (_, _) =>
        {
            preferences.Language = AppLanguage.CodeOf(language.SelectedIndex);
            AppLanguage.Apply(preferences.Language);
            ApplyPreferences();
            await SavePreferencesAsync();
            ShowToast(AppLanguage.T("toast.language.restart"));
        };

        var startup = new ComboBox { Header = "启动浏览器时", ItemsSource = new[] { "打开主页", "恢复上次的标签页" }, SelectedIndex = preferences.StartupMode == "restore" ? 1 : 0 };
        startup.SelectionChanged += async (_, _) => { preferences.StartupMode = startup.SelectedIndex == 1 ? "restore" : "homepage"; await SavePreferencesAsync(); };
        var newTabMode = new ComboBox { Header = "新建标签页时", ItemsSource = new[] { "打开主页", "打开空白页", "由扩展控制（替换新标签页）", "内置快速拨号页" }, SelectedIndex = preferences.NewTabMode == "blank" ? 1 : preferences.NewTabMode == "extension" ? 2 : preferences.NewTabMode == "builtin" ? 3 : 0 };
        var newTabHint = new TextBlock { Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        void UpdateNewTabHint() => newTabHint.Text = NewTabOverrideRecord is ExtensionRecord provider
            ? "当前新标签页由扩展“" + provider.Name + "”提供。"
            : preferences.NewTabMode == "builtin"
                ? "使用浏览器内置的快速拨号新标签页（搜索框 + 常用站点）。"
                : "当前没有扩展声明新标签页。安装带 chrome_url_overrides.newtab 的扩展后，可在“扩展”面板中点“设为新标签页”。";
        UpdateNewTabHint();
        newTabMode.SelectionChanged += async (_, _) =>
        {
            preferences.NewTabMode = newTabMode.SelectedIndex == 3 ? "builtin" : newTabMode.SelectedIndex == 2 ? "extension" : newTabMode.SelectedIndex == 1 ? "blank" : "homepage";
            await SavePreferencesAsync();
            UpdateNewTabHint();
        };

        var showTabs = new ToggleSwitch { Header = "显示标签栏", IsOn = preferences.ShowTabs };
        var showBookmarks = new ToggleSwitch { Header = "显示书签栏（仅有收藏条目时显示，默认关闭）", IsOn = preferences.ShowBookmarks };
        var showHomeButton = new ToggleSwitch { Header = "显示主页按钮（默认隐藏）", IsOn = preferences.ShowHomeButton };
        showTabs.Toggled += async (_, _) => { preferences.ShowTabs = showTabs.IsOn; Tabs.Visibility = showTabs.IsOn ? Visibility.Visible : Visibility.Collapsed; await SavePreferencesAsync(); };
        showBookmarks.Toggled += async (_, _) => { preferences.ShowBookmarks = showBookmarks.IsOn; UpdateBookmarkBarVisibility(); await SavePreferencesAsync(); };
        showHomeButton.Toggled += async (_, _) => { preferences.ShowHomeButton = showHomeButton.IsOn; HomeButton.Visibility = showHomeButton.IsOn ? Visibility.Visible : Visibility.Collapsed; await SavePreferencesAsync(); };

        ContentDialog settingsDialog = null;
        var shortcutsButton = new Button { Content = "自定义键盘快捷键…" };
        shortcutsButton.Click += (_, _) =>
        {
            settingsDialog?.Hide();
            RunAfterDialogCloses(ShowShortcutsDialog);
        };
        var wizardButton = new Button { Content = "重新运行首次设置向导…" };
        wizardButton.Click += (_, _) =>
        {
            settingsDialog?.Hide();
            RunAfterDialogCloses(() => _ = ShowSetupWizardAsync());
        };

        // ---- 下载 ----
        var askDownloadLocation = new ToggleSwitch { Header = "每次下载前询问保存位置", IsOn = preferences.AskDownloadLocation };
        askDownloadLocation.Toggled += async (_, _) => { preferences.AskDownloadLocation = askDownloadLocation.IsOn; DownloadManager.AskEachTime = askDownloadLocation.IsOn; await SavePreferencesAsync(); };
        var downloadFolderText = new TextBlock { Text = string.IsNullOrWhiteSpace(preferences.DownloadFolder) ? "未指定（使用系统“下载”文件夹）" : preferences.DownloadFolder, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };
        var chooseFolder = new Button { Content = "选择默认下载文件夹…" };
        chooseFolder.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;
                preferences.DownloadFolder = folder.Path;
                DownloadManager.DefaultFolder = folder.Path;
                downloadFolderText.Text = folder.Path;
                await SavePreferencesAsync();
            }
            catch (Exception ex) { await ShowMessageAsync("选择文件夹失败", ex.Message); }
        };

        // ---- 更新 ----
        string[] sourceTags = { "github", "gitee", "gitcode" }, sourceNames = { "GitHub 源", "Gitee 源", "GitCode 源" };
        var updateSource = new ComboBox { Header = "更新源", ItemsSource = sourceNames, SelectedIndex = Math.Max(0, Array.IndexOf(sourceTags, preferences.UpdateSource)), HorizontalAlignment = HorizontalAlignment.Stretch };
        updateSource.SelectionChanged += async (_, _) => { preferences.UpdateSource = sourceTags[Math.Max(0, updateSource.SelectedIndex)]; await SavePreferencesAsync(); };
        string[] frequencyTags = { "startup", "daily", "monthly", "quarterly", "never" };
        string[] frequencyNames = { "每次启动时检查", "每天检查一次", "每月检查一次", "每季度检查一次", "不自动检查" };
        var updateFrequency = new ComboBox { Header = "自动检查更新", ItemsSource = frequencyNames, SelectedIndex = Math.Max(0, Array.IndexOf(frequencyTags, preferences.UpdateFrequency)), HorizontalAlignment = HorizontalAlignment.Stretch };
        updateFrequency.SelectionChanged += async (_, _) => { preferences.UpdateFrequency = frequencyTags[Math.Max(0, updateFrequency.SelectedIndex)]; await SavePreferencesAsync(); };
        var checkUpdate = new Button { Content = "立即检查更新" };
        checkUpdate.Click += async (_, _) => { settingsDialog?.Hide(); RunAfterDialogCloses(() => _ = CheckForUpdatesAsync(true)); };
        var updateHint = new TextBlock { Text = "当前版本 v" + AppVersion + "。更新包下载源默认为 GitCode，也可切换 GitHub / Gitee 的官方 Release：发现新版本后自动下载，exe/msi 安装包在倒计时后自动安装并重启；若发布的是 zip 等压缩包，下载完成后会打开所在文件夹由您手动覆盖。仓库暂无 Release 或网络受限时会明确提示。", FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap };

        var exportConfig = new Button { Content = "导出配置…" };
        exportConfig.Click += async (_, _) => { settingsDialog?.Hide(); RunAfterDialogCloses(() => _ = ExportConfigurationAsync()); };

        var clearHistory = new Button { Content = "清除历史记录" };
        clearHistory.Click += async (_, _) => { history.Clear(); await SaveListAsync("history.json", history); Status.Text = "历史记录已清除。"; };
        var permissionsButton = new Button { Content = "查看／清空站点权限规则" };
        permissionsButton.Click += async (_, _) =>
        {
            var rules = LoadPermissionRules();
            var list = new StackPanel { Spacing = 6 };
            foreach (var rule in rules.OrderBy(pair => pair.Key)) list.Children.Add(new TextBlock { Text = rule.Key + " · " + (rule.Value ? "允许" : "拒绝"), TextWrapping = TextWrapping.Wrap });
            if (rules.Count == 0) list.Children.Add(new TextBlock { Text = "没有已保存规则。" });
            list.Children.Add(new Button { Content = "清空全部权限规则", Name = "ClearRules" });
            var ruleDialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "站点权限", Content = new ScrollViewer { Content = list, MaxHeight = 400 }, PrimaryButtonText = "关闭", SecondaryButtonText = "清空", CloseButtonText = "取消" };
            if (await ruleDialog.ShowAsync() == ContentDialogResult.Secondary) { await SaveListAsync("permissions.json", Array.Empty<PermissionRule>()); Status.Text = "站点权限规则已清空；当前已授予的 CEF 权限不会因此撤销。"; }
        };
        var clearData = new Button { Content = "清除 Cookie 与缓存…" };
        clearData.Click += async (_, _) =>
        {
            var result = await new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "清除浏览数据", Content = "将清除当前 CEF 配置目录的站点数据；登录状态也会被清除。", PrimaryButtonText = "清除", CloseButtonText = "取消" }.ShowAsync();
            if (result == ContentDialogResult.Primary) { try { await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile); Status.Text = "已清除 CEF 浏览数据。"; } catch (Exception ex) { await ShowMessageAsync("清除失败", ex.Message); } }
        };

        // ---- 外观：字体大小 ----
        var fontSize = new ComboBox { Header = "网页字体大小", ItemsSource = new[] { "小", "标准", "大", "特大" }, SelectedIndex = Math.Clamp(preferences.FontSize, 0, 3), HorizontalAlignment = HorizontalAlignment.Stretch };
        fontSize.SelectionChanged += async (_, _) => { preferences.FontSize = Math.Max(0, fontSize.SelectedIndex); ApplyFontSize(); await SavePreferencesAsync(); };

        // ---- 隐私与安全 ----
        var adBlock = new ToggleSwitch { Header = "广告 / 跟踪拦截（内置规则）", IsOn = preferences.AdBlockEnabled };
        adBlock.Toggled += async (_, _) => { preferences.AdBlockEnabled = adBlock.IsOn; AdBlocker.Enabled = adBlock.IsOn; await SavePreferencesAsync(); };
        var adList = new Button { Content = "高级：你阻止的广告…" };
        adList.Click += (_, _) => ShowBlockedAdsDialog();
        var protectionReport = new Button { Content = "查看保护报告" };
        protectionReport.Click += (_, _) => ShowProtectionReport();
        string[] cookieTags = { "none", "thirdparty", "all" };
        string[] cookieNames = { "不阻止 Cookie", "仅阻止第三方 Cookie", "阻止所有 Cookie" };
        var cookiePolicy = new ComboBox { Header = "Cookie 设置", ItemsSource = cookieNames, SelectedIndex = Math.Max(0, Array.IndexOf(cookieTags, preferences.CookiePolicy)), HorizontalAlignment = HorizontalAlignment.Stretch };
        cookiePolicy.SelectionChanged += async (_, _) =>
        {
            preferences.CookiePolicy = cookieTags[Math.Clamp(cookiePolicy.SelectedIndex, 0, 2)];
            if (Browser?.CoreWebView2 != null)
            {
                if (preferences.CookiePolicy == "all") ClearAllCookies(Browser.CoreWebView2);
                else if (preferences.CookiePolicy == "thirdparty")
                {
                    // 立即清理已保存的第三方 Cookie：仅保留与当前顶层页面同站的 Cookie。
                    string host = "";
                    try { host = new Uri(Browser.CoreWebView2.Source).Host.ToLowerInvariant(); } catch { }
                    await Browser.CoreWebView2.CookieManager.DeleteCookiesMatchingAsync(c =>
                    {
                        string domain = (c.Domain ?? "").TrimStart('.').ToLowerInvariant();
                        if (string.IsNullOrEmpty(domain) || string.IsNullOrEmpty(host)) return true;
                        return !(domain.Equals(host, StringComparison.Ordinal) ||
                                 domain.EndsWith("." + host, StringComparison.Ordinal) ||
                                 host.EndsWith("." + domain, StringComparison.Ordinal));
                    });
                }
            }
            await SavePreferencesAsync();
        };
        var webInspector = new Button { Content = "打开 Web 检查器（开发者工具）" };
        webInspector.Click += (_, _) => { try { Browser?.CoreWebView2?.OpenDevToolsWindow(); } catch (Exception ex) { _ = ShowMessageAsync("无法打开检查器", ex.Message); } };
        var clearBrowsing = new Button { Content = "清除浏览数据…" };
        clearBrowsing.Click += (_, _) => { settingsDialog?.Hide(); RunAfterDialogCloses(() => _ = ShowClearBrowsingDialog()); };
        var errorReport = new ToggleSwitch { Header = "自动上传错误报告到更新源 Issue", IsOn = preferences.ErrorReportUpload };
        errorReport.Toggled += async (_, _) => { preferences.ErrorReportUpload = errorReport.IsOn; ErrorReporter.Enabled = errorReport.IsOn; await SavePreferencesAsync(); };

        // ---- 密码管理器 ----
        var helloVault = new ToggleSwitch { Header = "查看密码时优先使用 Windows Hello", IsOn = preferences.HelloForVault };
        helloVault.Toggled += async (_, _) => { preferences.HelloForVault = helloVault.IsOn; await SavePreferencesAsync(); };
        var passwordManager = new Button { Content = "打开密码管理器…" };
        passwordManager.Click += (_, _) => { settingsDialog?.Hide(); RunAfterDialogCloses(() => _ = ShowPasswordManagerAsync()); };

        var privateWindow = new Button { Content = "打开隐私窗口" };
        privateWindow.Click += (_, _) => CreatePrivateWindow();

        // ---- 左右分栏：左侧分类导航，右侧内容区；“关于我们”固定在最末项 ----
        var navItems = new StackPanel { Spacing = 2, Padding = new Thickness(6, 8, 6, 8) };
        var contentHost = new Grid { Padding = new Thickness(16, 8, 8, 8) };
        var sections = new List<(string Title, StackPanel Panel)>();
        void AddSection(string title, params FrameworkElement[] children)
        {
            var sectionPanel = new StackPanel { Spacing = 10, Visibility = Visibility.Collapsed };
            foreach (var child in children) sectionPanel.Children.Add(child);
            sections.Add((title, sectionPanel));
            contentHost.Children.Add(sectionPanel);
        }

        var extraPanel = new StackPanel { Spacing = 10 };
        var aiPanel = new StackPanel { Spacing = 10 };
        AddSection("启动与主页", homepage, homepageButtons, homepageStatus, startup, newTabMode, newTabHint);
        AddSection("搜索与外观", search, theme, language, languageHint, fontSize, showTabs, showBookmarks, showHomeButton,
            new TextBlock { Text = "标签休眠：后台标签离开当前页面至少 5 分钟后才自动释放内存，重新选中时自动恢复。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
        AddSection("快捷键与下载", shortcutsButton, wizardButton, askDownloadLocation, chooseFolder, downloadFolderText);
        AddSection("隐私与安全", errorReport, clearBrowsing, adBlock, adList, protectionReport, cookiePolicy, webInspector,
            permissionsButton, clearHistory, clearData,
            new TextBlock { Text = "独立 CEF 配置文件与普通窗口隔离；关闭时删除该配置目录。下载文件单独保留。", TextWrapping = TextWrapping.Wrap },
            privateWindow);
        AddSection("浏览增强", extraPanel);
        AddSection("密码管理器", helloVault, passwordManager);
        AddSection("更新与配置", updateSource, updateFrequency, checkUpdate, updateHint, exportConfig);
        AddSection("AI 助手", aiPanel);

        var navButtons = new List<Button>();
        foreach (var section in sections)
        {
            var navButton = new Button
            {
                Content = section.Title,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 1, 0, 1),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6)
            };
            navButton.Click += (_, _) => SelectSettingsSection(section.Title);
            navButtons.Add(navButton);
            navItems.Children.Add(navButton);
        }

        void SelectSettingsSection(string title)
        {
            foreach (var (key, sectionPanel) in sections)
                sectionPanel.Visibility = key == title ? Visibility.Visible : Visibility.Collapsed;
            foreach (var navButton in navButtons)
                navButton.Background = (string)navButton.Content == title
                    ? ResolveThemeBrush("ControlFillColorDefaultBrush", new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 224, 234, 255)))
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
        SelectSettingsSection("启动与主页");

        // 设置里的“关于我们”直接指向统一的“关于我们”对话框（原更多菜单入口已移除）。
        var aboutNavButton = new Button
        {
            Content = "关于我们",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 1, 0, 1),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6)
        };
        aboutNavButton.Click += (_, _) =>
        {
            try { settingsDialog?.Hide(); } catch { }
            RunAfterDialogCloses(() => _ = ShowAboutAsync());
        };
        navItems.Children.Add(aboutNavButton);

        // 左右分栏各自独立滚动：左侧分类导航固定，右侧内容区超长时单独滚动，避免两栏一起滑动；
        // 高度随窗口自适应，避免小窗口下 ContentDialog 自带滚动条把整块内容一起滚动。
        double settingsHeight = Math.Min(560, Math.Max(360, RootGrid.ActualHeight - 220));
        var root = new Grid { MinWidth = 820, Height = settingsHeight, MaxHeight = 620 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(new Border
        {
            Child = new ScrollViewer
            {
                Content = navItems,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            },
            BorderBrush = ResolveThemeBrush("ControlStrokeColorDefaultBrush", new SolidColorBrush(Microsoft.UI.Colors.LightGray)),
            BorderThickness = new Thickness(0, 0, 1, 0)
        });
        var contentScroll = new ScrollViewer
        {
            Content = contentHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(contentScroll, 1);
        root.Children.Add(contentScroll);

        var dialog = MakeDialog("设置", root, 820, 620, scrollable: false);
        settingsDialog = dialog;
        BuildExtraSettings(extraPanel, settingsDialog);
        BuildAiSettings(aiPanel, settingsDialog);
        _ = dialog.ShowAsync();
    }

    private void RunAfterDialogCloses(Action action) =>
        PageArea.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => action());

    private static void AddTimeline(Microsoft.UI.Xaml.Media.Animation.Storyboard board, Microsoft.UI.Xaml.Media.Animation.Timeline animation, DependencyObject target, string property)
    {
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        board.Children.Add(animation);
    }

    private async Task ShowSetupWizardAsync()
    {
        // 2.0.1 Annual：全屏科技感启动动画 + 极简分步引导（语言 → 核心偏好 → 启动与界面 → 可选 AI）。
        IntroOverlayVisible = true;
        UpdateCefHostBounds();
        var overlayBg = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        overlayBg.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(255, 10, 28, 62), Offset = 0 });
        overlayBg.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(255, 20, 36, 92), Offset = 0.48 });
        overlayBg.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(255, 12, 54, 86), Offset = 1 });
        var overlay = new Grid
        {
            Background = overlayBg,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(overlay, 0);
        Grid.SetRowSpan(overlay, RootGrid.RowDefinitions.Count);
        RootGrid.Children.Add(overlay);

        var cBlue = Microsoft.UI.ColorHelper.FromArgb(255, 80, 172, 255);
        var cCyan = Microsoft.UI.ColorHelper.FromArgb(255, 88, 236, 255);
        var cViolet = Microsoft.UI.ColorHelper.FromArgb(255, 156, 120, 255);

        // ---- 全屏科技感背景（启动动画与向导卡片共用，避免纯黑底） ----
        // 装饰元素放在 0x0 Canvas 中：只绘制、不贡献期望尺寸，避免 WinUI 窗口被自动撑大。
        var decor = new Microsoft.UI.Xaml.Controls.Canvas { Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var backdrop = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, IsHitTestVisible = false };
        backdrop.Children.Add(decor);
        overlay.Children.Add(backdrop);

        var glowBrush = new RadialGradientBrush();
        glowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(220, 48, 148, 255), Offset = 0 });
        glowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(105, 36, 120, 255), Offset = 0.5 });
        glowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 10, 28, 62), Offset = 1 });
        var glow = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 940, Height = 940, Fill = glowBrush };
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(glow, -470); Microsoft.UI.Xaml.Controls.Canvas.SetTop(glow, -470);
        decor.Children.Add(glow);

        var violetGlowBrush = new RadialGradientBrush();
        violetGlowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(145, 132, 88, 255), Offset = 0 });
        violetGlowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 132, 88, 255), Offset = 1 });
        var violetGlow = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 620, Height = 620, Fill = violetGlowBrush };
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(violetGlow, 180); Microsoft.UI.Xaml.Controls.Canvas.SetTop(violetGlow, -420);
        decor.Children.Add(violetGlow);

        var tealGlowBrush = new RadialGradientBrush();
        tealGlowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(140, 46, 210, 230), Offset = 0 });
        tealGlowBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 46, 210, 230), Offset = 1 });
        var tealGlow = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 560, Height = 560, Fill = tealGlowBrush };
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(tealGlow, -480); Microsoft.UI.Xaml.Controls.Canvas.SetTop(tealGlow, 150);
        decor.Children.Add(tealGlow);

        // 科技感网格线
        var gridLineBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(46, 120, 210, 255));
        for (int i = -6; i <= 6; i++)
        {
            var hLine = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 1500, Height = 1, Fill = gridLineBrush };
            Microsoft.UI.Xaml.Controls.Canvas.SetLeft(hLine, -750);
            Microsoft.UI.Xaml.Controls.Canvas.SetTop(hLine, i * 90);
            decor.Children.Add(hLine);
            var vLine = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 1, Height = 1000, Fill = gridLineBrush };
            Microsoft.UI.Xaml.Controls.Canvas.SetLeft(vLine, i * 110);
            Microsoft.UI.Xaml.Controls.Canvas.SetTop(vLine, -500);
            decor.Children.Add(vLine);
        }

        var ringRotate = new RotateTransform { CenterX = 0.5, CenterY = 0.5 };
        var orbit = new Grid { Width = 340, Height = 340, RenderTransform = ringRotate };
        orbit.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 340, Height = 340, Stroke = new SolidColorBrush(cCyan), StrokeThickness = 1.6,
            Opacity = 0.68, StrokeDashArray = new Microsoft.UI.Xaml.Media.DoubleCollection { 4, 14 }
        });
        var dot1 = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(cCyan), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(166, -3, 0, 0) };
        var dot2 = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 5, Height = 5, Fill = new SolidColorBrush(cBlue), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 168, -2) };
        orbit.Children.Add(dot1); orbit.Children.Add(dot2);
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(orbit, -170); Microsoft.UI.Xaml.Controls.Canvas.SetTop(orbit, -170);
        decor.Children.Add(orbit);

        var ring2 = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 248, Height = 248, Stroke = new SolidColorBrush(cBlue), StrokeThickness = 1, Opacity = 0.35 };
        var ring3 = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 430, Height = 430, Stroke = new SolidColorBrush(cViolet), StrokeThickness = 0.8, Opacity = 0.2 };
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(ring3, -215); Microsoft.UI.Xaml.Controls.Canvas.SetTop(ring3, -215);
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(ring2, -124); Microsoft.UI.Xaml.Controls.Canvas.SetTop(ring2, -124);
        decor.Children.Add(ring3); decor.Children.Add(ring2);

        var sweepRotate = new RotateTransform { CenterX = 0.5, CenterY = 0.5 };
        var sweepBrush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 0) };
        sweepBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 72, 230, 255), Offset = 0 });
        sweepBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(90, 72, 230, 255), Offset = 0.9 });
        sweepBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 72, 230, 255), Offset = 1 });
        var sweep = new Grid { Width = 560, Height = 560, RenderTransform = sweepRotate };
        sweep.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 2, Height = 280, Fill = sweepBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top });
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(sweep, -280); Microsoft.UI.Xaml.Controls.Canvas.SetTop(sweep, -280);
        decor.Children.Add(sweep);

        var intro = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        var center = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 12, IsHitTestVisible = false };
        var logo = new Image { Width = 88, Height = 88, HorizontalAlignment = HorizontalAlignment.Center };
        try { logo.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory, "favicon-set", "favicon-128x128.png"))); } catch { }
        var wizardLight = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 244, 250, 255));
        var wizardSoft = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(245, 210, 232, 255));
        var wizardInputBg = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 34, 58, 100));
        var wizardInputBorder = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(190, 104, 184, 255));
        var wizardButtonBg = new SolidColorBrush(Microsoft.UI.Colors.White);
        var wizardButtonBorder = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(220, 150, 215, 255));
        var wizardAccentBg = new SolidColorBrush(Microsoft.UI.Colors.White);
        var wizardButtonText = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 18, 42, 92));
        void StyleWizardText(Control element, bool bold = true)
        {
            element.Foreground = wizardLight;
            if (bold) element.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        }
        void StyleWizardInput(Control control)
        {
            control.Background = wizardInputBg;
            control.BorderBrush = wizardInputBorder;
            control.BorderThickness = new Thickness(1);
            control.GetType().GetProperty("CornerRadius")?.SetValue(control, new CornerRadius(8));
            StyleWizardText(control);
        }
        void StyleWizardButton(Button button, bool primary = false)
        {
            var white = primary ? wizardAccentBg : wizardButtonBg;
            button.Background = white;
            button.BorderBrush = primary ? wizardButtonBorder : wizardInputBorder;
            button.BorderThickness = new Thickness(1);
            button.CornerRadius = new CornerRadius(8);
            button.Foreground = wizardButtonText;
            button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            // 覆盖 WinUI Button 默认主题资源，确保悬停/按下/禁用时也不会变成深色或蓝色。
            button.Resources["ButtonBackground"] = white;
            button.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 236, 244, 255));
            button.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 220, 232, 255));
            button.Resources["ButtonBackgroundDisabled"] = white;
        }
        void SetWizardHeader(object control, string text)
        {
            var header = new TextBlock
            {
                Text = text, Foreground = wizardLight,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 14,
                Margin = new Thickness(0, 0, 0, 4)
            };
            control.GetType().GetProperty("Header")?.SetValue(control, header);
            if (control is Microsoft.UI.Xaml.FrameworkElement element)
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(element, text);
        }

        var introTitle = new TextBlock
        {
            Text = AppLanguage.T("wizard.welcome.title"), FontSize = 24, FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = wizardLight,
            HorizontalAlignment = HorizontalAlignment.Center, CharacterSpacing = 80
        };
        var introVer = new TextBlock
        {
            Text = AppVersion + "  ·  " + AppInfo.Codename.ToUpperInvariant(), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new SolidColorBrush(cCyan), HorizontalAlignment = HorizontalAlignment.Center, CharacterSpacing = 180
        };
        var introTag = new TextBlock
        {
            Text = AppLanguage.T("wizard.welcome.tagline"), FontSize = 13, Opacity = 0.92, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = wizardSoft,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        center.Children.Add(logo); center.Children.Add(introTitle); center.Children.Add(introVer); center.Children.Add(introTag);
        var centerScale = new ScaleTransform { ScaleX = 0.86, ScaleY = 0.86 };
        center.RenderTransform = centerScale;
        center.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        center.Opacity = 0;
        intro.Children.Add(center);

        var progressTrack = new Border
        {
            Width = 220, Height = 2, CornerRadius = new CornerRadius(1),
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(60, 120, 170, 255)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 74)
        };
        var progressFillBorder = new Border
        {
            Width = 0, Height = 2, CornerRadius = new CornerRadius(1), HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(cCyan)
        };
        progressTrack.Child = progressFillBorder;
        intro.Children.Add(progressTrack);

        var skipIntroButton = new Button
        {
            Content = AppLanguage.T("wizard.skip"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 34),
            Padding = new Thickness(18, 6, 18, 6), FontSize = 12
        };
        StyleWizardButton(skipIntroButton, true);
        intro.Children.Add(skipIntroButton);
        overlay.Children.Add(intro);

        var easing = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseInOut };
        var introBoard = new Storyboard();
        var fadeCenter = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(750)), EasingFunction = easing, EnableDependentAnimation = true };
        AddTimeline(introBoard, fadeCenter, center, "Opacity");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0.86, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(850)), EasingFunction = easing, EnableDependentAnimation = true }, centerScale, "ScaleX");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0.86, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(850)), EasingFunction = easing, EnableDependentAnimation = true }, centerScale, "ScaleY");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 360, Duration = new Duration(TimeSpan.FromSeconds(7)), RepeatBehavior = RepeatBehavior.Forever }, ringRotate, "Angle");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 360, To = 0, Duration = new Duration(TimeSpan.FromSeconds(5)), RepeatBehavior = RepeatBehavior.Forever }, sweepRotate, "Angle");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 0.75, Duration = new Duration(TimeSpan.FromMilliseconds(800)), EasingFunction = easing, EnableDependentAnimation = true }, ring2, "Opacity");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 0.35, Duration = new Duration(TimeSpan.FromMilliseconds(1000)), EasingFunction = easing, EnableDependentAnimation = true }, ring3, "Opacity");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 220, Duration = new Duration(TimeSpan.FromMilliseconds(1800)), EasingFunction = easing, EnableDependentAnimation = true }, progressFillBorder, "Width");
        // 光晕持续呼吸、轨道与扫描光束持续旋转：整个向导期间背景始终保持循环动态。
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0.62, To = 1, Duration = new Duration(TimeSpan.FromSeconds(3.2)), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EnableDependentAnimation = true }, glow, "Opacity");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0.45, To = 0.95, Duration = new Duration(TimeSpan.FromSeconds(4.1)), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EnableDependentAnimation = true }, violetGlow, "Opacity");
        AddTimeline(introBoard, new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0.5, To = 1, Duration = new Duration(TimeSpan.FromSeconds(3.7)), AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EnableDependentAnimation = true }, tealGlow, "Opacity");

        var introDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherTimer introTimer = null;
        void CompleteIntro()
        {
            if (introTimer != null) introTimer.Stop();
            introDone.TrySetResult(true);
        }
        intro.Loaded += (_, _) =>
        {
            try { introBoard.Begin(); } catch { }
            introTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
            introTimer.Tick += (_, _) => CompleteIntro();
            introTimer.Start();
        };
        skipIntroButton.Click += (_, _) => CompleteIntro();
        await introDone.Task;
        intro.Visibility = Visibility.Collapsed;

        // ---- 极简向导卡片 ----
        var cardGlassBrush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 1) };
        cardGlassBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(240, 22, 42, 84), Offset = 0 });
        cardGlassBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(238, 42, 34, 102), Offset = 1 });
        var cardTransform = new TranslateTransform { Y = 18 };
        var card = new Border
        {
            Width = 520, MaxWidth = 620, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(16), Padding = new Thickness(28, 24, 28, 22),
            Background = cardGlassBrush,
            BorderBrush = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(215, 104, 204, 255)),
            BorderThickness = new Thickness(1),
            RenderTransform = cardTransform,
            Visibility = Visibility.Collapsed
        };
        var cardContent = new StackPanel { Spacing = 14 };
        var cardShell = new Grid();
        cardShell.Children.Add(cardContent);
        var cardSheen = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 0) };
        cardSheen.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 255, 255, 255), Offset = 0 });
        cardSheen.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(130, 255, 255, 255), Offset = 0.5 });
        cardSheen.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 255, 255, 255), Offset = 1 });
        cardShell.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(20, 0, 20, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Background = cardSheen,
            IsHitTestVisible = false
        });
        card.Child = cardShell;
        var cardAccentBrush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0, 0), EndPoint = new Windows.Foundation.Point(1, 0) };
        cardAccentBrush.GradientStops.Add(new GradientStop { Color = Microsoft.UI.ColorHelper.FromArgb(0, 88, 236, 255), Offset = 0 });
        cardAccentBrush.GradientStops.Add(new GradientStop { Color = cCyan, Offset = 0.5 });
        cardAccentBrush.GradientStops.Add(new GradientStop { Color = cViolet, Offset = 1 });
        cardContent.Children.Add(new Border { Height = 2, CornerRadius = new CornerRadius(1), Background = cardAccentBrush, Margin = new Thickness(0, 0, 0, 2) });
        var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        var dotViews = new List<Border>();
        for (int i = 0; i < 4; i++)
        {
            var d = new Border { Width = 20, Height = 3, CornerRadius = new CornerRadius(1), Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(120, 190, 235, 255)) };
            dotViews.Add(d); dots.Children.Add(d);
        }
        cardContent.Children.Add(dots);
        var headline = new TextBlock { FontSize = 22, FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = wizardLight, HorizontalAlignment = HorizontalAlignment.Center };
        var subline = new TextBlock { FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(cCyan), HorizontalAlignment = HorizontalAlignment.Center, CharacterSpacing = 110 };
        cardContent.Children.Add(headline); cardContent.Children.Add(subline);

        var stepLang = new StackPanel { Spacing = 8 };
        var langCombo = new ComboBox { Header = AppLanguage.T("wizard.language.header"), ItemsSource = AppLanguage.DisplayNames, SelectedIndex = AppLanguage.IndexOf(preferences.Language), HorizontalAlignment = HorizontalAlignment.Stretch };
        StyleWizardInput(langCombo);
        var langHint = new TextBlock { FontSize = 12, Opacity = 0.9, Foreground = wizardSoft, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        stepLang.Children.Add(langCombo); stepLang.Children.Add(langHint);

        var stepBasic = new StackPanel { Spacing = 10 };
        var homepageBox = new TextBox { Header = AppLanguage.T("wizard.home.header"), Text = preferences.Homepage };
        StyleWizardInput(homepageBox);
        var homepageHint = new TextBlock { Opacity = 0.9, Foreground = wizardSoft, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 12 };
        var presetRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, url) in new[] { ("Baidu", "https://www.baidu.com/"), ("Bing", "https://cn.bing.com/"), ("Google", "https://www.google.com/") })
        {
            var button = new Button { Content = label, Padding = new Thickness(12, 5, 12, 5), FontSize = 12, CornerRadius = new CornerRadius(8) };
            StyleWizardButton(button);
            var target = url; button.Click += (_, _) => homepageBox.Text = target;
            presetRow.Children.Add(button);
        }
        var wizardSearch = new ComboBox { Header = AppLanguage.T("wizard.search.header"), ItemsSource = new[] { "百度", "必应", "谷歌", "搜狗", "360" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var wizardTheme = new ComboBox { Header = AppLanguage.T("wizard.theme.header"), ItemsSource = new[] { AppLanguage.T("wizard.theme.0"), AppLanguage.T("wizard.theme.1"), AppLanguage.T("wizard.theme.2") }, SelectedIndex = Math.Clamp(preferences.Theme, 0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
        StyleWizardInput(wizardSearch); StyleWizardInput(wizardTheme);
        stepBasic.Children.Add(homepageBox); stepBasic.Children.Add(presetRow); stepBasic.Children.Add(homepageHint); stepBasic.Children.Add(wizardSearch); stepBasic.Children.Add(wizardTheme);

        var stepStartup = new StackPanel { Spacing = 10 };
        var wizardStartup = new ComboBox { Header = AppLanguage.T("wizard.startup.header"), ItemsSource = new[] { "打开主页", "恢复上次标签页" }, SelectedIndex = preferences.StartupMode == "restore" ? 1 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var wizardNewTab = new ComboBox { Header = AppLanguage.T("wizard.newtab.header"), ItemsSource = new[] { "打开主页", "空白页", "由扩展控制（如有）", "内置快速拨号页" }, SelectedIndex = preferences.NewTabMode == "blank" ? 1 : preferences.NewTabMode == "extension" ? 2 : preferences.NewTabMode == "builtin" ? 3 : 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        StyleWizardInput(wizardStartup); StyleWizardInput(wizardNewTab);
        var wizardBookmarks = new ToggleSwitch { Header = AppLanguage.T("wizard.bookmarks"), IsOn = preferences.ShowBookmarks };
        var wizardFindBar = new ToggleSwitch { Header = AppLanguage.T("wizard.findbar"), IsOn = preferences.FindBarEnabled };
        StyleWizardText(wizardBookmarks); StyleWizardText(wizardFindBar);
        stepStartup.Children.Add(wizardStartup); stepStartup.Children.Add(wizardNewTab); stepStartup.Children.Add(wizardBookmarks); stepStartup.Children.Add(wizardFindBar);

        var stepAi = new StackPanel { Spacing = 8 };
        var wizardAiEnable = new ToggleSwitch { Header = AppLanguage.T("wizard.ai.enable"), IsOn = false };
        var wizardAiEndpoint = new TextBox { Header = AppLanguage.T("wizard.ai.endpoint"), PlaceholderText = "https://api.openai.com/v1" };
        var wizardAiKey = new PasswordBox { Header = AppLanguage.T("wizard.ai.key"), PlaceholderText = "—" };
        var wizardAiModel = new TextBox { Header = AppLanguage.T("wizard.ai.model"), Text = "gpt-4o-mini" };
        StyleWizardText(wizardAiEnable); StyleWizardInput(wizardAiEndpoint); StyleWizardInput(wizardAiKey); StyleWizardInput(wizardAiModel);
        stepAi.Children.Add(wizardAiEnable); stepAi.Children.Add(wizardAiEndpoint); stepAi.Children.Add(wizardAiKey); stepAi.Children.Add(wizardAiModel);

        var steps = new List<StackPanel> { stepLang, stepBasic, stepStartup, stepAi };
        var stepTitles = new[] { "wizard.language.header", "wizard.home.header", "wizard.startup.header", "wizard.ai.enable" };
        // 按窗口实际高度（DIP）限制步骤内容高度：卡片内边距、标题、圆点、页脚按钮与间距约占 260 DIP，
        // 剩余空间全部留给可滚动步骤内容，避免小窗口/高 DPI 下页脚按钮被压缩或裁切。
        double wizardAvailableHeight = RootGrid.ActualHeight > 0 ? RootGrid.ActualHeight : 461;
        // 上限 190 DIP：即使向导在窗口完成最终居中前创建（此时 ActualHeight 偏大），
        // 卡片总高也能稳定落在 ~430 DIP 内，保证页脚白色按钮完整显示。
        double wizardBodyMaxHeight = Math.Max(120, Math.Min(190, wizardAvailableHeight - 260));
        var body = new ScrollViewer { Content = stepLang, MaxHeight = wizardBodyMaxHeight, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        cardContent.Children.Add(body);

        var backButton = new Button { Content = AppLanguage.T("wizard.back"), MinWidth = 88, CornerRadius = new CornerRadius(8) };
        StyleWizardButton(backButton);
        var nextButton = new Button { Content = AppLanguage.T("wizard.next"), MinWidth = 96 };
        StyleWizardButton(nextButton, true);
        var skipButton = new Button { Content = AppLanguage.T("wizard.skip"), FontSize = 12 };
        StyleWizardButton(skipButton);
        var footer = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(skipButton);
        var navRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        navRow.Children.Add(backButton); navRow.Children.Add(nextButton);
        Grid.SetColumn(navRow, 1); footer.Children.Add(navRow);
        cardContent.Children.Add(footer);
        overlay.Children.Add(card);
        card.Visibility = Visibility.Visible;

        int currentStep = 0;
        void LocalizeWizard()
        {
            headline.Text = AppLanguage.T(stepTitles[currentStep]);
            subline.Text = AppVersion + "  ·  " + AppInfo.Codename.ToUpperInvariant() + "  ·  " + (currentStep + 1) + " / " + steps.Count;
            SetWizardHeader(langCombo, AppLanguage.T("wizard.language.header"));
            langHint.Text = AppLanguage.T("wizard.language.hint");
            SetWizardHeader(homepageBox, AppLanguage.T("wizard.home.header"));
            int searchSel = Math.Max(0, wizardSearch.SelectedIndex);
            SetWizardHeader(wizardSearch, AppLanguage.T("wizard.search.header"));
            wizardSearch.ItemsSource = new[] { AppLanguage.T("wizard.search.0"), AppLanguage.T("wizard.search.1"), AppLanguage.T("wizard.search.2"), AppLanguage.T("wizard.search.3"), AppLanguage.T("wizard.search.4") };
            wizardSearch.SelectedIndex = searchSel;
            int themeSel = wizardTheme.SelectedIndex < 0 ? Math.Clamp(preferences.Theme, 0, 2) : wizardTheme.SelectedIndex;
            SetWizardHeader(wizardTheme, AppLanguage.T("wizard.theme.header"));
            wizardTheme.ItemsSource = new[] { AppLanguage.T("wizard.theme.0"), AppLanguage.T("wizard.theme.1"), AppLanguage.T("wizard.theme.2") };
            wizardTheme.SelectedIndex = themeSel;
            int startupSel = Math.Max(0, wizardStartup.SelectedIndex);
            SetWizardHeader(wizardStartup, AppLanguage.T("wizard.startup.header"));
            wizardStartup.ItemsSource = new[] { AppLanguage.T("wizard.startup.0"), AppLanguage.T("wizard.startup.1") };
            wizardStartup.SelectedIndex = startupSel;
            int newTabSel = Math.Max(0, wizardNewTab.SelectedIndex);
            SetWizardHeader(wizardNewTab, AppLanguage.T("wizard.newtab.header"));
            wizardNewTab.ItemsSource = new[] { AppLanguage.T("wizard.newtab.0"), AppLanguage.T("wizard.newtab.1"), AppLanguage.T("wizard.newtab.2"), AppLanguage.T("wizard.newtab.3") };
            wizardNewTab.SelectedIndex = newTabSel;
            SetWizardHeader(wizardBookmarks, AppLanguage.T("wizard.bookmarks"));
            SetWizardHeader(wizardFindBar, AppLanguage.T("wizard.findbar"));
            SetWizardHeader(wizardAiEnable, AppLanguage.T("wizard.ai.enable"));
            SetWizardHeader(wizardAiEndpoint, AppLanguage.T("wizard.ai.endpoint"));
            SetWizardHeader(wizardAiKey, AppLanguage.T("wizard.ai.key"));
            SetWizardHeader(wizardAiModel, AppLanguage.T("wizard.ai.model"));
            backButton.Content = AppLanguage.T("wizard.back");
            nextButton.Content = currentStep == steps.Count - 1 ? AppLanguage.T("wizard.finish") : AppLanguage.T("wizard.next");
            skipButton.Content = AppLanguage.T("wizard.skip");
            introTitle.Text = AppLanguage.T("wizard.welcome.title");
            introTag.Text = AppLanguage.T("wizard.welcome.tagline");
            skipIntroButton.Content = AppLanguage.T("wizard.skip");
        }

        void ShowStep(int index)
        {
            currentStep = Math.Clamp(index, 0, steps.Count - 1);
            for (int i = 0; i < steps.Count; i++) steps[i].Visibility = i == currentStep ? Visibility.Visible : Visibility.Collapsed;
            var stepPanel = steps[currentStep];
            body.Content = stepPanel;
            try
            {
                var stepTransform = new TranslateTransform { Y = 12 };
                stepPanel.RenderTransform = stepTransform;
                stepPanel.Opacity = 0;
                var stepBoard = new Storyboard();
                AddTimeline(stepBoard, new DoubleAnimation
                {
                    From = 12, To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(300)),
                    EasingFunction = new BackEase { Amplitude = 0.3, EasingMode = EasingMode.EaseOut }
                }, stepTransform, "Y");
                AddTimeline(stepBoard, new DoubleAnimation
                {
                    From = 0, To = 1,
                    Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                    EnableDependentAnimation = true
                }, stepPanel, "Opacity");
                stepBoard.Begin();
            }
            catch { stepPanel.Opacity = 1; }
            for (int i = 0; i < dotViews.Count; i++)
                dotViews[i].Background = new SolidColorBrush(i == currentStep ? cCyan : Microsoft.UI.ColorHelper.FromArgb(90, 130, 200, 255));
            backButton.Visibility = currentStep == 0 ? Visibility.Collapsed : Visibility.Visible;
            LocalizeWizard();
        }

        langCombo.SelectionChanged += (_, _) =>
        {
            string selected = AppLanguage.CodeOf(langCombo.SelectedIndex);
            if (selected == AppLanguage.Current) return;
            AppLanguage.Apply(selected);
            preferences.Language = selected;
            ApplyPreferences();
            LocalizeWizard();
        };

        async Task ApplyAsync()
        {
            var value = NormalizeHomepage(homepageBox.Text) ?? preferences.Homepage;
            if (homepageBox.Text != value) homepageBox.Text = value;
            preferences.Homepage = value;
            string[] searchPrefixes = { "https://www.baidu.com/s?wd=", "https://cn.bing.com/search?q=", "https://www.google.com/search?q=", "https://www.sogou.com/web?query=", "https://www.so.com/s?q=" };
            preferences.SearchUrl = searchPrefixes[Math.Max(0, wizardSearch.SelectedIndex)];
            preferences.Theme = wizardTheme.SelectedIndex;
            preferences.StartupMode = wizardStartup.SelectedIndex == 1 ? "restore" : "homepage";
            preferences.NewTabMode = wizardNewTab.SelectedIndex == 3 ? "builtin" : wizardNewTab.SelectedIndex == 2 ? "extension" : wizardNewTab.SelectedIndex == 1 ? "blank" : "homepage";
            preferences.ShowBookmarks = wizardBookmarks.IsOn;
            preferences.FindBarEnabled = wizardFindBar.IsOn;
            preferences.AiEnabled = wizardAiEnable.IsOn;
            preferences.AiEndpoint = wizardAiEndpoint.Text?.Trim() ?? "";
            preferences.AiApiKey = wizardAiKey.Password ?? "";
            preferences.AiModel = string.IsNullOrWhiteSpace(wizardAiModel.Text) ? "gpt-4o-mini" : wizardAiModel.Text.Trim();
            preferences.Language = AppLanguage.CodeOf(langCombo.SelectedIndex);
            preferences.WizardCompleted = true;
            ApplyPreferences();
            await SavePreferencesAsync();
        }

        var wizardDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void FinishWizard() { wizardDone.TrySetResult(true); }
        backButton.Click += (_, _) => { if (currentStep > 0) ShowStep(currentStep - 1); };
        nextButton.Click += async (_, _) =>
        {
            if (currentStep == 1)
            {
                var normalized = NormalizeHomepage(homepageBox.Text);
                if (normalized == null) { homepageHint.Text = AppLanguage.T("wizard.home.invalid"); return; }
                homepageBox.Text = normalized;
            }
            if (currentStep < steps.Count - 1) { ShowStep(currentStep + 1); return; }
            try { await ApplyAsync(); } catch (Exception ex) { AppLog.Exception("WIZARD", ex); }
            FinishWizard();
        };
        skipButton.Click += async (_, _) =>
        {
            try
            {
                preferences.Language = AppLanguage.CodeOf(langCombo.SelectedIndex);
                preferences.WizardCompleted = true;
                ApplyPreferences();
                await SavePreferencesAsync();
            }
            catch (Exception ex) { AppLog.Exception("WIZARD", ex); }
            FinishWizard();
        };
        ShowStep(0);
        card.Opacity = 0;
        var cardFade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(320)), EnableDependentAnimation = true };
        var cardRise = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 18, To = 0, Duration = new Duration(TimeSpan.FromMilliseconds(420)), EasingFunction = new Microsoft.UI.Xaml.Media.Animation.BackEase { Amplitude = 0.32, EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut } };
        var cardBoard = new Storyboard();
        AddTimeline(cardBoard, cardFade, card, "Opacity");
        AddTimeline(cardBoard, cardRise, cardTransform, "Y");
        card.Loaded += (_, _) => { try { cardBoard.Begin(); } catch { card.Opacity = 1; } };

        await wizardDone.Task;
        try { introBoard.Stop(); } catch { }
        RootGrid.Children.Remove(overlay);
        IntroOverlayVisible = false;
        UpdateCefHostBounds();
        Status.Text = AppLanguage.T("wizard.done.status");
    }

    private void ShowShortcutsDialog()
    {
        var panel = new StackPanel { Spacing = 8, MinWidth = 560 };
        var gestureLabels = new Dictionary<string, TextBlock>();
        foreach (var action in ShortcutActions)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock { Text = action.Name, Width = 150, VerticalAlignment = VerticalAlignment.Center });
            var gesture = new TextBlock { Text = FormatGesture(GetShortcut(action.Id)), Width = 170, VerticalAlignment = VerticalAlignment.Center };
            gestureLabels[action.Id] = gesture;
            row.Children.Add(gesture);
            var edit = new Button { Content = "修改" };
            var id = action.Id; var name = action.Name;
            edit.Click += async (_, _) =>
            {
                var captured = await CaptureShortcutAsync(name);
                if (captured == null) return;
                foreach (var other in ShortcutActions)
                {
                    if (other.Id == id) continue;
                    var existing = GetShortcut(other.Id);
                    if (existing.Key == captured.Key && existing.Ctrl == captured.Ctrl && existing.Shift == captured.Shift && existing.Alt == captured.Alt)
                    {
                        await ShowMessageAsync("快捷键冲突", "该组合已被“" + other.Name + "”使用，请换一个。");
                        return;
                    }
                }
                preferences.Shortcuts[id] = captured;
                await SavePreferencesAsync();
                gestureLabels[id].Text = FormatGesture(captured);
                Status.Text = "快捷键“" + name + "”已更新。";
            };
            row.Children.Add(edit);
            panel.Children.Add(row);
        }
        panel.Children.Add(new TextBlock { Text = "提示：网页内容获得焦点时，浏览器快捷键不会拦截网页自身的按键。", Opacity = 0.7, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var dialog = MakeDialog("自定义键盘快捷键",
            new ScrollViewer { Content = panel, MaxHeight = 480 }, 560, 480,
            primaryText: "关闭", secondaryText: "全部恢复默认", closeText: null);
        dialog.SecondaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            foreach (var action in ShortcutActions) preferences.Shortcuts[action.Id] = DefaultShortcut(action.Id);
            await SavePreferencesAsync();
            foreach (var pair in gestureLabels) pair.Value.Text = FormatGesture(GetShortcut(pair.Key));
            Status.Text = "快捷键已恢复默认。";
        };
        _ = dialog.ShowAsync();
    }

    private async Task<ShortcutDefinition> CaptureShortcutAsync(string actionName)
    {
        ShortcutDefinition captured = null;
        var hint = new TextBlock { Text = "请按下新的快捷键组合（需包含 Ctrl 或 Alt，或使用 F1–F12）。", TextWrapping = TextWrapping.Wrap };
        var preview = new TextBox { Text = "等待按键…", IsReadOnly = true, FontSize = 16 };
        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = "为“" + actionName + "”录制快捷键" });
        panel.Children.Add(preview); panel.Children.Add(hint);
        panel.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (e.Key is Windows.System.VirtualKey.Control or Windows.System.VirtualKey.Shift or Windows.System.VirtualKey.Menu or Windows.System.VirtualKey.Escape) return;
            bool control = IsKeyDown(Windows.System.VirtualKey.Control);
            bool shift = IsKeyDown(Windows.System.VirtualKey.Shift);
            bool alt = IsKeyDown(Windows.System.VirtualKey.Menu);
            bool functionKey = (int)e.Key >= (int)Windows.System.VirtualKey.F1 && (int)e.Key <= (int)Windows.System.VirtualKey.F12;
            if (!control && !alt && !functionKey) { hint.Text = "请至少包含 Ctrl 或 Alt，或使用 F1–F12 功能键。"; return; }
            captured = new ShortcutDefinition { Key = (int)e.Key, Ctrl = control, Shift = shift, Alt = alt };
            preview.Text = FormatGesture(captured);
            hint.Text = "已录制，点击“确定”应用。";
            e.Handled = true;
        }), true);
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "录制快捷键", Content = panel, PrimaryButtonText = "确定", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        preview.Loaded += (_, _) => preview.Focus(FocusState.Programmatic);
        await dialog.ShowAsync();
        return captured;
    }

    private void CreatePrivateWindow()
    {
        try
        {
            var window = new MainWindow(true);
            window.Activate();
            _ = window.InitializeBrowserAsync();
        }
        catch (Exception ex) { _ = ShowMessageAsync("打开隐私窗口失败", ex.Message); }
    }

    private async Task ConfirmPrivateNavigationAsync(ContentDialog dialog, string target)
    {
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) { privateConfirmed = true; Browser?.CoreWebView2?.Navigate(target); }
    }

    private bool IsSearchInput(string input)
    {
        input = (input ?? "").Trim();
        if (input.Length == 0 || input == "about:blank") return false;
        if (IsExtensionUrl(input)) return false;
        if (Uri.TryCreate(input, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https")) return false;
        if (!input.Any(char.IsWhiteSpace) && !input.Contains("://") && (input.Contains('.') || input.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) && Uri.TryCreate("https://" + input, UriKind.Absolute, out _)) return false;
        return true;
    }

    private void RememberSearch(string query)
    {
        query = (query ?? "").Trim();
        if (query.Length == 0) return;
        searchQueries.RemoveAll(q => string.Equals(q, query, StringComparison.OrdinalIgnoreCase));
        searchQueries.Insert(0, query);
        if (searchQueries.Count > 30) searchQueries.RemoveRange(30, searchQueries.Count - 30);
        _ = SaveListAsync("search-history.json", searchQueries);
    }

    private void SearchHistory_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (var query in searchQueries.Take(25))
        {
            var item = new MenuFlyoutItem { Text = query, Icon = MenuIcon("") };
            string text = query;
            item.Click += (_, _) => { Address.Text = text; NavigateAddress(); };
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuFlyoutItem { Text = "暂无搜索记录", IsEnabled = false });
        menu.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "清除搜索记录" };
        clear.Click += async (_, _) => { searchQueries.Clear(); await SaveListAsync("search-history.json", searchQueries); Status.Text = "搜索记录已清除。"; };
        menu.Items.Add(clear);
        menu.ShowAt(sender as FrameworkElement ?? Tabs);
    }

    private void NavigateAddress()
    {
        if (Browser?.CoreWebView2 == null) return;
        string input = Address.Text;
        if (IsSearchInput(input)) RememberSearch(input);
        string target = Resolve(input);
        if (privateMode && !privateConfirmed)
        {
            _ = ConfirmPrivateNavigationAsync(new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "隐私浏览提示", Content = "此窗口使用独立浏览器配置文件；关闭时会删除该配置。下载文件会保留。", PrimaryButtonText = "继续", CloseButtonText = "取消" }, target);
            return;
        }
        Browser.CoreWebView2.Navigate(target);
    }

    private void Address_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; NavigateAddress(); }
    }

    private void Address_GotFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            AddressBorder.BorderBrush = ResolveThemeBrush("AccentFillColorDefaultBrush",
                new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x2F, 0x7B, 0xFF)));
        }
        catch { }
    }

    private void Address_LostFocus(object sender, RoutedEventArgs e)
    {
        try
        {
            AddressBorder.BorderBrush = ResolveThemeBrush("ControlStrokeColorDefaultBrush",
                new SolidColorBrush(Microsoft.UI.Colors.LightGray));
        }
        catch { }
    }

    private async void PrintPreview_Click(object sender, RoutedEventArgs e) => await PrintAsync(CoreWebView2PrintDialogKind.Browser);
    private async Task PrintAsync(CoreWebView2PrintDialogKind kind)
    {
        try
        {
            if (Browser.CoreWebView2 == null) throw new InvalidOperationException("浏览器还未初始化。");
            Browser.CoreWebView2.ShowPrintUI(kind);
        }
        catch (Exception ex) { await ShowMessageAsync("打印失败", ex.Message); }
    }

    private async void QrCode_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string url = Browser.CoreWebView2?.Source;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                throw new InvalidOperationException("请先打开一个网页。");
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
            using var qr = new PngByteQRCode(data);
            byte[] png = qr.GetGraphic(10);
            using var stream = new MemoryStream(png);
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
            var dialog = new ContentDialog
            {
                XamlRoot = Browser.XamlRoot, Title = "网页二维码",
                Content = new Image { Source = bitmap, Width = 280, Height = 280 },
                PrimaryButtonText = "保存 PNG", CloseButtonText = "关闭"
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            var picker = new FileSavePicker { SuggestedFileName = "网页二维码" };
            picker.FileTypeChoices.Add("PNG 图片", new List<string> { ".png" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file != null) await File.WriteAllBytesAsync(file.Path, png);
        }
        catch (Exception ex) { await ShowMessageAsync("生成二维码失败", ex.Message); }
    }

    private async void SavePdf_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Browser.CoreWebView2 == null) throw new InvalidOperationException("浏览器还未初始化。");
            var picker = new FileSavePicker { SuggestedFileName = "网页", SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeChoices.Add("PDF 文档", new List<string> { ".pdf" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            bool saved = await Browser.CoreWebView2.PrintToPdfAsync(file.Path, null);
            if (!saved) await ShowMessageAsync("保存失败", "CEF 未能生成 PDF。");
        }
        catch (Exception ex) { await ShowMessageAsync("保存 PDF 失败", ex.Message); }
    }

    // 模仿 Microsoft Edge 的扩展入口：点击拼图按钮弹出锚定下拉菜单，网页始终保留在后方。
    // 使用 MenuFlyout（WinUI 会为其创建独立 PopupWindowSiteBridge 顶层窗口），
    // 由 CefWinUiHost 的 Z 序同步提升到 CEF 网页宿主之上，因此网页不会消失。
    private async void Extensions_Click(object sender, RoutedEventArgs e) => await ShowExtensionFlyoutAsync();

    private async Task ShowExtensionFlyoutAsync()
    {
        if (privateMode)
        {
            await ShowMessageAsync("隐私窗口", "隐私窗口使用独立配置文件，不启用扩展。");
            return;
        }
        if (Browser?.CoreWebView2 == null)
        {
            await ShowMessageAsync("扩展", "浏览器尚未初始化，请稍后再试。");
            return;
        }
        CloseCefPopup();
        List<CoreWebView2BrowserExtension> extensions;
        try { extensions = (await Browser.CoreWebView2.Profile.GetBrowserExtensionsAsync()).Where(item => !IsBuiltInExtension(item)).ToList(); }
        catch (Exception ex) { await ShowMessageAsync("读取扩展失败", ex.Message); return; }

        var menu = new Microsoft.UI.Xaml.Controls.MenuFlyout();
        var manage = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "管理扩展", Icon = MenuIcon("\uE7B8") };
        manage.Click += (_, _) => RunAfterDialogCloses(() => _ = ShowExtensionsAsync());
        menu.Items.Add(manage);
        var import = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "导入 CRX…", Icon = MenuIcon("\uE8B5") };
        import.Click += (_, _) => RunAfterDialogCloses(() => _ = ImportCrxAsync());
        menu.Items.Add(import);
        var perms = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "查看 Web 权限", Icon = MenuIcon("\uE9D3") };
        perms.Click += (_, _) => RunAfterDialogCloses(() => _ = ShowPermissionManagerAsync());
        menu.Items.Add(perms);

        if (extensions.Count == 0)
        {
            menu.Items.Add(new Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator());
            menu.Items.Add(new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "尚未安装第三方扩展，点击“导入 CRX…”添加。" });
        }
        foreach (var extension in extensions)
        {
            menu.Items.Add(new Microsoft.UI.Xaml.Controls.MenuFlyoutSeparator());
            var record = GetExtensionRecord(extension.Id);
            var details = ReadExtensionManifestDetails(record);
            var group = new Microsoft.UI.Xaml.Controls.MenuFlyoutSubItem { Text = extension.Name };
            var icon = LoadExtensionIcon(record);
            if (icon != null)
                group.Icon = new Microsoft.UI.Xaml.Controls.IconSourceElement { IconSource = new Microsoft.UI.Xaml.Controls.ImageIconSource { ImageSource = icon } };
            else
                group.Icon = new FontIcon { Glyph = "\uE7B8", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets") };

            bool pinned = preferences.PinnedExtensions.Contains(extension.Id);
            var pinItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = pinned ? "从工具栏取消固定" : "固定到工具栏", Icon = MenuIcon(pinned ? "\uE77A" : "\uE718") };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(pinItem, "pin-extension-" + extension.Id);
            pinItem.Click += async (_, _) =>
            {
                if (pinned) preferences.PinnedExtensions.Remove(extension.Id);
                else if (!preferences.PinnedExtensions.Contains(extension.Id)) preferences.PinnedExtensions.Add(extension.Id);
                await SavePreferencesAsync();
                await RefreshExtensionUiAsync();
            };
            group.Items.Add(pinItem);

            var toggleItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = extension.IsEnabled ? "停用" : "启用" };
            toggleItem.Click += async (_, _) =>
            {
                try { await extension.EnableAsync(!extension.IsEnabled); await RefreshExtensionUiAsync(); }
                catch (Exception ex) { await ShowMessageAsync("更新扩展失败", ex.Message); }
            };
            group.Items.Add(toggleItem);

            if (!string.IsNullOrWhiteSpace(details.PopupPage) || !extension.IsEnabled)
            {
                var actionItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "打开扩展浮层" };
                actionItem.Click += (_, _) => RunAfterDialogCloses(() => _ = ShowExtensionPopupAsync(extension, record, ExtensionPinnedBar.Children.OfType<Button>().FirstOrDefault(b => Equals(b.Tag, extension.Id)) ?? ExtensionsButton));
                group.Items.Add(actionItem);
            }
            var openPage = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "打开插件页面", Icon = MenuIcon("\uE8A7") };
            openPage.Click += async (_, _) => await OpenExtensionPageAsync(extension, record);
            group.Items.Add(openPage);
            if (!string.IsNullOrWhiteSpace(details.OptionsPage))
            {
                var options = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "扩展选项", Icon = MenuIcon("\uE713") };
                options.Click += (_, _) => OpenExtensionPageAt(extension.Id, details.OptionsPage);
                group.Items.Add(options);
            }
            if (record != null && !string.IsNullOrWhiteSpace(record.NewTabPage))
            {
                bool active = preferences.NewTabMode == "extension" && preferences.NewTabOverrideId == extension.Id;
                var useAsNewTab = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = active ? "新标签页：使用中" : "设为新标签页" };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(useAsNewTab, "use-as-newtab-" + extension.Id);
                useAsNewTab.Click += async (_, _) =>
                {
                    preferences.NewTabMode = "extension";
                    preferences.NewTabOverrideId = extension.Id;
                    await SavePreferencesAsync();
                    await RefreshExtensionUiAsync();
                    Status.Text = "新标签页已改为由扩展“" + extension.Name + "”控制。";
                };
                group.Items.Add(useAsNewTab);
            }
            var detailsItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = "详细信息与设置…" };
            detailsItem.Click += (_, _) => RunAfterDialogCloses(() => _ = ShowExtensionActionsAsync(extension));
            group.Items.Add(detailsItem);
            var removeItem = new Microsoft.UI.Xaml.Controls.MenuFlyoutItem { Text = record?.BuiltIn == true ? "内置扩展" : "移除", Icon = MenuIcon("\uE74D"), IsEnabled = record?.BuiltIn != true };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(removeItem, "remove-extension-" + extension.Id);
            removeItem.Click += async (_, _) => await RemoveExtensionAsync(extension);
            group.Items.Add(removeItem);

            menu.Items.Add(group);
        }
        try { menu.ShowAt(ExtensionsButton); }
        catch (Exception ex) { AppLog.Write("EXT-UI", "显示扩展菜单失败：" + ex.Message); }
    }

    private async Task ImportCrxAsync()
    {
        string target = null;
        bool installed = false;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
            picker.FileTypeFilter.Add(".crx");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            string root = Path.Combine(appDataPath, "Extensions");
            Directory.CreateDirectory(root);
            string name = Path.GetFileNameWithoutExtension(file.Name);
            string safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            target = Path.Combine(root, safe + "_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(target);
            using var stream = await file.OpenStreamForReadAsync();
            await ExtractCrxToFolderAsync(stream, target);
            string manifestPath = Path.Combine(target, "manifest.json");
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            var manifest = doc.RootElement;
            string extName = manifest.TryGetProperty("name", out var n) ? n.GetString() ?? name : name;
            string permissions = manifest.TryGetProperty("permissions", out var p) ? p.ToString() : "未声明";
            string newTabPage = ReadNewTabOverride(manifest);
            var confirm = new ContentDialog
            {
                XamlRoot = Browser.XamlRoot,
                Title = "安装扩展：" + extName,
                Content = "版本：" + (manifest.TryGetProperty("version", out var v) ? v.ToString() : "未知") + "\nManifest：MV" + (manifest.TryGetProperty("manifest_version", out var mv) ? mv.ToString() : "2/3") + "\n申请权限：" + permissions + "\n" + (manifest.TryGetProperty("host_permissions", out var h) ? "站点权限：" + h.ToString() : "未声明 host_permissions") + (string.IsNullOrEmpty(newTabPage) ? "" : "\n新标签页：" + newTabPage) + "\n\n独立 CEF 扩展引擎将加载 manifest 中的 content_scripts、web_accessible_resources、 MV2 background / MV3 service_worker、declarativeNetRequest 规则与扩展页面，并提供常用 chrome.* API 兼容桥。请仅安装可信来源文件。",
                PrimaryButtonText = "安装", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary) { Directory.Delete(target, true); return; }
            var extension = await Browser.CoreWebView2.Profile.AddBrowserExtensionAsync(target);
            installed = true;
            var canonical = extension;
            await SavePreferencesAsync();
            await RefreshExtensionUiAsync();
            await ShowMessageAsync("扩展已安装", $"{canonical.Name}\nID: {canonical.Id}\n扩展已随浏览器常驻并固定到工具栏" + (string.IsNullOrEmpty(newTabPage) ? "。" : "，或设为新标签页。"));
        }
        catch (Exception ex)
        {
            AppLog.Exception("EXT-IMPORT", ex);
            if (!installed && target != null) try { Directory.Delete(target, true); } catch { }
            await ShowMessageAsync("扩展安装失败", ex.Message);
        }
    }

    // 将 CRX 解压到目标目录。包含 CRX2/CRX3 头校验、大小限制与 zip-slip 防护。
    private static async Task ExtractCrxToFolderAsync(Stream stream, string target)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (new string(reader.ReadChars(4)) != "Cr24") throw new InvalidDataException("不是有效 CRX 文件。");
        uint version = reader.ReadUInt32();
        long zipOffset;
        if (version == 3)
        {
            uint headerLength = reader.ReadUInt32();
            if (headerLength == 0 || headerLength > 1024 * 1024 || headerLength > stream.Length - stream.Position) throw new InvalidDataException("CRX3 头无效。");
            zipOffset = stream.Position + headerLength;
        }
        else if (version == 2)
        {
            uint publicKeyLength = reader.ReadUInt32();
            uint signatureLength = reader.ReadUInt32();
            long headerLength = (long)publicKeyLength + signatureLength;
            if (publicKeyLength == 0 || signatureLength == 0 || headerLength > 1024 * 1024 || headerLength > stream.Length - stream.Position)
                throw new InvalidDataException("CRX2 头无效。");
            zipOffset = stream.Position + headerLength;
        }
        else throw new InvalidDataException("不支持的 CRX 版本：" + version);
        if (zipOffset >= stream.Length) throw new InvalidDataException("CRX 内容为空或头损坏。");
        long payloadLength = stream.Length - zipOffset;
        if (payloadLength <= 0 || payloadLength > 512L * 1024 * 1024) throw new InvalidDataException("CRX 内容大小超出限制。");
        string zipPath = target + ".package.zip";
        try
        {
            stream.Position = zipOffset;
            using (var zipStream = File.Create(zipPath)) stream.CopyTo(zipStream);
            using var archive = new ZipArchive(File.OpenRead(zipPath), ZipArchiveMode.Read);
            if (archive.Entries.Count > 10000) throw new InvalidDataException("扩展文件数量过多。");
            long totalLength = 0;
            foreach (var entry in archive.Entries)
            {
                totalLength = checked(totalLength + entry.Length);
                if (entry.Length > 128L * 1024 * 1024 || totalLength > 512L * 1024 * 1024)
                    throw new InvalidDataException("扩展解压大小超出限制。");
                string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (relative.Contains(':')) throw new InvalidDataException("扩展包含无效文件路径。");
                if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(x => x == "..")) throw new InvalidDataException("扩展包含越界文件路径。");
                string output = Path.GetFullPath(Path.Combine(target, relative));
                if (!output.StartsWith(target + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("扩展包含越界文件路径。");
                if (string.IsNullOrEmpty(Path.GetFileName(output))) { Directory.CreateDirectory(output); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                using var src = entry.Open();
                using var dst = File.Create(output);
                src.CopyTo(dst);
            }
            if (archive.Entries.Count == 0) throw new InvalidDataException("CRX 中没有任何扩展文件。");
        }
        finally { try { File.Delete(zipPath); } catch { } }
    }

    // 内置“万象星核 NovaBay”扩展：首次运行时解压随程序分发的 CRX，并注册到扩展引擎。
    private async Task EnsureBuiltInExtensionAsync(CoreWebView2 core)
    {
        if (privateMode || core == null) return;
        await builtInExtensionGate.WaitAsync();
        try
        {
            string crxPath = Path.Combine(AppContext.BaseDirectory, "BuiltInExtensions", "novabay.crx");
            if (!File.Exists(crxPath)) { AppLog.Write("EXTENSION", "未找到内置扩展包：" + crxPath); return; }
            string root = Path.Combine(appDataPath, "BuiltInExtensions");
            string target = Path.Combine(root, BuiltInExtensionFolder);
            Directory.CreateDirectory(root);
            string marker = Path.Combine(target, ".crx-stamp");
            string stamp = File.GetLastWriteTimeUtc(crxPath).Ticks + ":" + new FileInfo(crxPath).Length;
            bool refreshed = false;
            if (!File.Exists(Path.Combine(target, "manifest.json")) || !File.Exists(marker) || File.ReadAllText(marker) != stamp)
            {
                if (Directory.Exists(target)) try { Directory.Delete(target, true); } catch { }
                Directory.CreateDirectory(target);
                using (var stream = File.OpenRead(crxPath)) await ExtractCrxToFolderAsync(stream, target);
                File.WriteAllText(marker, stamp);
                refreshed = true;
                AppLog.Write("EXTENSION", "内置扩展已解压到：" + target);
            }
            var installed = (await core.Profile.GetBrowserExtensionsAsync()).ToList();
            var existing = installed.FirstOrDefault(item => string.Equals(item.Name, BuiltInExtensionName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Id, GetExtensionRecordIdForBuiltIn(), StringComparison.OrdinalIgnoreCase));
            if (existing != null && refreshed) CefExtensionEngine.Invalidate();
            if (existing == null)
            {
                var extension = await core.Profile.AddBrowserExtensionAsync(target);
                AppLog.Write("EXTENSION", "内置扩展注册返回：" + (extension == null ? "(null)" : extension.Id + "/" + extension.Name));
                if (extension == null) return;
                var live = await core.Profile.GetBrowserExtensionsAsync();
                existing = live.FirstOrDefault(item => string.Equals(item.Id, extension.Id, StringComparison.OrdinalIgnoreCase))
                    ?? live.FirstOrDefault(item => string.Equals(item.Name, extension.Name, StringComparison.OrdinalIgnoreCase))
                    ?? extension;
                AppLog.Write("EXTENSION", "内置扩展已注册，ID=" + existing.Id);
            }
            string newTabPage = null;
            string manifestPath = Path.Combine(target, "manifest.json");
            if (File.Exists(manifestPath))
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
                newTabPage = ReadNewTabOverride(document.RootElement);
            }
            var record = preferences.ExtensionRecords.FirstOrDefault(item => item.Id == existing.Id || item.BuiltIn);
            if (record == null)
            {
                record = new ExtensionRecord { Id = existing.Id };
                preferences.ExtensionRecords.Add(record);
            }
            record.Id = existing.Id;
            record.Name = existing.Name;
            record.Folder = target;
            record.NewTabPage = newTabPage;
            record.Enabled = existing.IsEnabled;
            record.BuiltIn = true;
            if (!preferences.PinnedExtensions.Contains(existing.Id)) preferences.PinnedExtensions.Add(existing.Id);
            await SavePreferencesAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("EXTENSION", "安装内置扩展失败：" + ex);
            System.Diagnostics.Debug.WriteLine("安装内置扩展失败：" + ex);
        }
        finally { builtInExtensionGate.Release(); }
    }

    private string GetExtensionRecordIdForBuiltIn() =>
        preferences.ExtensionRecords?.FirstOrDefault(item => item.BuiltIn)?.Id;

    private ExtensionRecord GetExtensionRecord(string id) => preferences.ExtensionRecords?.FirstOrDefault(record => record.Id == id);

    private static string ReadNewTabOverride(JsonElement manifest)
    {
        if (manifest.TryGetProperty("chrome_url_overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Object
            && overrides.TryGetProperty("newtab", out var page) && page.ValueKind == JsonValueKind.String)
            return page.GetString();
        return null;
    }

    private static string ReadJsonString(JsonElement parent, string property)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return null;
    }

    private static void ReadJsonStringArray(JsonElement parent, string property, List<string> target)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array) return;
        foreach (var item in value.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String) target.Add(item.GetString());
    }

    private static ExtensionManifestDetails ReadExtensionManifestDetails(ExtensionRecord record)
    {
        var result = new ExtensionManifestDetails();
        string folder = record?.Folder;
        if (string.IsNullOrWhiteSpace(folder) || !File.Exists(Path.Combine(folder, "manifest.json"))) return result;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "manifest.json")));
            var root = document.RootElement;
            result.Description = ReadJsonString(root, "description");
            result.Version = ReadJsonString(root, "version");
            result.Incognito = ReadJsonString(root, "incognito");
            result.NewTabPage = ReadNewTabOverride(root);
            result.SidePanelPage = root.TryGetProperty("side_panel", out var sidePanel) ? ReadJsonString(sidePanel, "default_path") : null;
            if (root.TryGetProperty("options_ui", out var optionsUi)) result.OptionsPage = ReadJsonString(optionsUi, "page");
            foreach (var actionKey in new[] { "action", "browser_action", "page_action" })
            {
                if (!root.TryGetProperty(actionKey, out var action)) continue;
                result.PopupPage = ReadJsonString(action, "default_popup");
                if (result.PopupPage != null) break;
            }
            result.ManifestVersion = ReadJsonString(root, "manifest_version");
            if (root.TryGetProperty("background", out var background))
            {
                result.ServiceWorker = ReadJsonString(background, "service_worker");
                result.BackgroundPage = ReadJsonString(background, "page");
                ReadJsonStringArray(background, "scripts", result.BackgroundScripts);
            }
            ReadJsonStringArray(root, "permissions", result.Permissions);
            ReadJsonStringArray(root, "host_permissions", result.HostPermissions);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("读取扩展清单失败：" + ex.Message); }
        return result;
    }

    private static string FriendlyPermissionName(string permission) =>
        permission != null && FriendlyPermissionNames.TryGetValue(permission, out var name) ? name + "（" + permission + "）" : permission;

    private static FrameworkElement BuildInfoLine(string label, string value)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var labelBlock = new TextBlock { Text = label, FontSize = 12, Opacity = 0.62, TextWrapping = TextWrapping.Wrap };
        var valueBlock = new TextBlock { Text = value ?? string.Empty, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(labelBlock, 0);
        Grid.SetColumn(valueBlock, 1);
        grid.Children.Add(labelBlock);
        grid.Children.Add(valueBlock);
        return grid;
    }

    private bool TryMigrateExtensionRecord(CoreWebView2BrowserExtension extension)
    {
        try
        {
            string root = Path.Combine(appDataPath, "Extensions");
            if (!Directory.Exists(root)) return false;
            foreach (var folder in Directory.EnumerateDirectories(root))
            {
                string manifestPath = Path.Combine(folder, "manifest.json");
                if (!File.Exists(manifestPath)) continue;
                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                var manifest = document.RootElement;
                string name = manifest.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
                if (!string.Equals(name, extension.Name, StringComparison.OrdinalIgnoreCase)) continue;
                preferences.ExtensionRecords.Add(new ExtensionRecord { Id = extension.Id, Name = extension.Name, Folder = folder, NewTabPage = ReadNewTabOverride(manifest), Enabled = extension.IsEnabled });
                return true;
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("迁移扩展记录失败：" + ex); }
        return false;
    }

    private static bool IsBuiltInExtension(CoreWebView2BrowserExtension extension) =>
        extension?.Name != null && extension.Name.StartsWith("Microsoft ", StringComparison.OrdinalIgnoreCase);

    private async Task RefreshExtensionUiAsync(CoreWebView2 core = null)
    {
        ExtensionPinnedBar.Children.Clear();
        core ??= Browser?.CoreWebView2;
        if (privateMode || core == null) { ExtensionPinnedBar.Visibility = Visibility.Collapsed; return; }
        IReadOnlyList<CoreWebView2BrowserExtension> extensions;
        try { extensions = (await core.Profile.GetBrowserExtensionsAsync()).Where(item => !IsBuiltInExtension(item)).ToList(); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("读取扩展失败：" + ex); return; }
        var ids = extensions.Select(item => item.Id).ToHashSet();
        bool changed = preferences.PinnedExtensions.RemoveAll(id => !ids.Contains(id)) > 0;
        foreach (var extension in extensions)
        {
            var record = GetExtensionRecord(extension.Id);
            if (record == null && TryMigrateExtensionRecord(extension)) { changed = true; record = GetExtensionRecord(extension.Id); }
            if (record != null && record.Enabled != extension.IsEnabled) { record.Enabled = extension.IsEnabled; changed = true; }
        }
        if (preferences.ExtensionRecords.RemoveAll(record => !ids.Contains(record.Id)) > 0) changed = true;
        if (preferences.NewTabMode == "extension" && !ids.Contains(preferences.NewTabOverrideId ?? string.Empty))
        {
            preferences.NewTabMode = "homepage";
            preferences.NewTabOverrideId = null;
            changed = true;
            Status.Text = "提供新标签页的扩展已不可用，已回退到主页。";
        }
        if (changed) await SavePreferencesAsync();
        foreach (var extension in extensions.Where(item => preferences.PinnedExtensions.Contains(item.Id)))
        {
            var record = GetExtensionRecord(extension.Id);
            var button = new Button
            {
                Width = 36,
                Height = 36,
                Padding = new Thickness(0),
                Margin = new Thickness(1),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(8),
                VerticalAlignment = VerticalAlignment.Center
            };
            var extensionIcon = LoadExtensionIcon(record);
            if (extensionIcon != null)
            {
                button.Content = new Image { Width = 18, Height = 18, Source = extensionIcon, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            }
            else
            {
                button.Content = new FontIcon { Glyph = "\uE7B8", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 15 };
            }
            button.Opacity = extension.IsEnabled ? 1.0 : 0.5;
            button.Tag = extension.Id;
            ApplyExtensionActionBadge(button, extension.Name, CefExtensionRuntime.GetActionState(extension.Id));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, extension.Name);
            var leftHint = string.IsNullOrWhiteSpace(ReadExtensionManifestDetails(record).PopupPage) ? "左键：在页面中显示扩展卡牌/面板" : "左键：显示扩展浮层（点击外部或按 Esc 关闭）";
            ToolTipService.SetToolTip(button, extension.Name + "\n" + extension.Id + "\n" + leftHint + "　右键：网站访问权限与选项" + (extension.IsEnabled ? "" : "\n（已停用）"));
            var target = extension;
            var targetRecord = record;
            // 左键：Edge 风格锚定浮层（再次点击同一图标可关闭）；右键：网站访问权限/选项/删除/取消固定等菜单。
            button.Click += async (_, _) =>
            {
                if (IsCefPopupOpenFor(button)) { CloseCefPopup(); return; }
                await ShowExtensionPopupAsync(target, targetRecord, button);
            };
            button.RightTapped += async (_, _) => await ShowExtensionContextMenuAsync(target, button);
            ExtensionPinnedBar.Children.Add(button);
        }
        ExtensionPinnedBar.Visibility = ExtensionPinnedBar.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // 从扩展解压目录的 manifest.json 读取扩展自身图标（icons / action.default_icon）；失败返回 null 由调用方回退通用图标。
    private static Microsoft.UI.Xaml.Media.ImageSource LoadExtensionIcon(ExtensionRecord record)
    {
        try
        {
            string folder = record?.Folder;
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
            string manifestPath = Path.Combine(folder, "manifest.json");
            if (!File.Exists(manifestPath)) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = document.RootElement;
            string relPath = null;
            int bestSize = -1;
            if (root.TryGetProperty("icons", out var icons) && icons.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in icons.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String) continue;
                    int size = int.TryParse(prop.Name, out var parsed) ? parsed : 0;
                    if (size >= bestSize) { bestSize = size; relPath = prop.Value.GetString(); }
                }
            }
            foreach (var actionKey in new[] { "action", "browser_action", "page_action" })
            {
                if (!root.TryGetProperty(actionKey, out var action) || action.ValueKind != JsonValueKind.Object) continue;
                if (!action.TryGetProperty("default_icon", out var defaultIcon)) continue;
                if (defaultIcon.ValueKind == JsonValueKind.String)
                {
                    if (bestSize < 32) { bestSize = 32; relPath = defaultIcon.GetString(); }
                }
                else if (defaultIcon.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in defaultIcon.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String) continue;
                        int size = int.TryParse(prop.Name, out var parsed) ? parsed : 0;
                        if (size >= bestSize) { bestSize = size; relPath = prop.Value.GetString(); }
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(relPath)) return null;
            relPath = relPath.TrimStart(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(folder, relPath));
            if (!File.Exists(fullPath)) return null;
            if (fullPath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) return null;
            string fileUri = "file:///" + fullPath.Replace(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            bitmap.UriSource = new Uri(fileUri, UriKind.Absolute);
            return bitmap;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("加载扩展图标失败：" + ex.Message);
            return null;
        }
    }

    // ================= 扩展站点访问权限：以独立 Chromium 内核的扩展启停策略 + 站点权限规则实现真实可调 =================
    private readonly HashSet<string> tempClickGrantedExtensions = new();
    private readonly object tempClickGrantsSync = new();

    internal void GrantExtensionClickAccess(string extensionId, string domain)
    {
        if (string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(domain)) return;
        lock (tempClickGrantsSync) tempClickGrantedExtensions.Add(extensionId + "|" + domain);
        RefreshCefExtensionSnapshots();
    }

    internal bool HasExtensionClickGrant(string extensionId, string domain)
    {
        if (string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(domain)) return false;
        lock (tempClickGrantsSync) return tempClickGrantedExtensions.Contains(extensionId + "|" + domain);
    }

    private static readonly string[] TwoLevelTlds =
    {
        "com.cn", "net.cn", "org.cn", "gov.cn", "edu.cn", "co.uk", "org.uk", "com.au", "co.jp", "com.hk", "com.tw"
    };

    private static string GetMainDomain(string urlOrHost)
    {
        try
        {
            string host = urlOrHost ?? "";
            if (Uri.TryCreate(host, UriKind.Absolute, out var uri)) host = uri.Host;
            host = host.Trim().TrimStart('.').ToLowerInvariant();
            var parts = host.Split('.');
            if (parts.Length <= 2) return host;
            string tail = parts[^2] + "." + parts[^1];
            if (Array.IndexOf(TwoLevelTlds, tail) >= 0 && parts.Length >= 3) return parts[^3] + "." + tail;
            return tail;
        }
        catch { return ""; }
    }

    private string ExtensionAccessMode(string extensionId) =>
        extensionSiteAccessSnapshot.TryGetValue(extensionId, out var mode) ? mode : "all";

    private string ExtensionAllowedDomain(string extensionId) =>
        extensionAllowedHostsSnapshot.TryGetValue(extensionId, out var host) ? host : "";

    private async Task SetExtensionSiteAccessAsync(CoreWebView2BrowserExtension extension, string mode, string host)
    {
        preferences.ExtensionSiteAccess ??= new Dictionary<string, string>();
        preferences.ExtensionAllowedHosts ??= new Dictionary<string, string>();
        preferences.ExtensionSiteAccess[extension.Id] = mode;
        if (!string.IsNullOrWhiteSpace(host)) preferences.ExtensionAllowedHosts[extension.Id] = host;
        else preferences.ExtensionAllowedHosts.Remove(extension.Id);
        await SavePreferencesAsync();
        await ApplyExtensionSiteAccessAsync(extension);
        await RefreshExtensionUiAsync();
        Status.Text = "扩展“" + extension.Name + "”的网站访问权限已更新。";
    }

    private async Task ApplyExtensionSiteAccessAsync(CoreWebView2BrowserExtension extension)
    {
        try
        {
            string mode = ExtensionAccessMode(extension.Id);
            string currentDomain = GetMainDomain(Browser?.CoreWebView2?.Source ?? "");
            string allowedDomain = ExtensionAllowedDomain(extension.Id);
            bool shouldEnable = mode switch
            {
                "current" => !string.IsNullOrEmpty(allowedDomain) && currentDomain == allowedDomain,
                "click" => !string.IsNullOrEmpty(allowedDomain) && currentDomain == allowedDomain &&
                           HasExtensionClickGrant(extension.Id, currentDomain),
                _ => true
            };
            if (extension.IsEnabled != shouldEnable) await extension.EnableAsync(shouldEnable);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("应用扩展站点权限失败：" + ex.Message); }
    }

    private async Task ApplyAllExtensionSiteAccessAsync()
    {
        try
        {
            if (privateMode || Browser?.CoreWebView2 == null) return;
            var extensions = await Browser.CoreWebView2.Profile.GetBrowserExtensionsAsync();
            foreach (var extension in extensions)
                if (!IsBuiltInExtension(extension)) await ApplyExtensionSiteAccessAsync(extension);
        }
        catch { }
    }

    // 仅 manifest 中显式声明 action.default_popup 时才显示扩展浮层；
    // 否则左键应触发 chrome.action.onClicked，让扩展在当前页面注入卡牌/面板，
    // 不能回退到 newtab/options/sidepanel 或任意 popup.html，否则会盖出一张空白白板。
    private static string ExtensionPopupPage(ExtensionManifestDetails details, ExtensionRecord record) =>
        details?.PopupPage;

    // 左键点击工具栏扩展：有 default_popup 时显示浮层；无 popup 时触发 chrome.action.onClicked，
    // 让扩展直接把卡牌/面板注入当前页面，而不是在独立弹窗中展示。
    private async Task ShowExtensionPopupAsync(CoreWebView2BrowserExtension extension, ExtensionRecord record, FrameworkElement anchor)
    {
        var details = ReadExtensionManifestDetails(record);
        if (string.IsNullOrWhiteSpace(details.PopupPage) || environment == null)
        {
            CloseCefPopup();
            if (extension.IsEnabled)
                CefExtensionRuntime.FireActionClicked(extension.Id, Browser?.CoreWebView2?.Source ?? "", Browser?.CoreWebView2?.DocumentTitle ?? "");
            return;
        }
        string domain = GetMainDomain(Browser?.CoreWebView2?.Source ?? "");
        string mode = ExtensionAccessMode(extension.Id);
        if (mode == "click" && !string.IsNullOrEmpty(domain))
        {
            GrantExtensionClickAccess(extension.Id, domain);
            await ApplyExtensionSiteAccessAsync(extension);
        }
        else if (extension.IsEnabled && mode == "current" && !string.IsNullOrEmpty(domain) && domain == ExtensionAllowedDomain(extension.Id))
        {
            await ApplyExtensionSiteAccessAsync(extension);
        }

        // Edge 风格：有 default_popup 时直接在工具栏图标下方弹出独立浮层窗口，无全屏暗层，网页保持可见。
        string page = ExtensionPopupPage(details, record);
        if (string.IsNullOrWhiteSpace(page) || environment == null)
        {
            CloseCefPopup();
            if (extension.IsEnabled)
                CefExtensionRuntime.FireActionClicked(extension.Id, Browser?.CoreWebView2?.Source ?? "", Browser?.CoreWebView2?.DocumentTitle ?? "");
            return;
        }
        var popupView = new Chaoguang.Desktop.Cef.CefWebView();
        ShowCefPopup(popupView, anchor, extension.Name);
        _ = LoadPopupPageAsync(popupView, extension.Id, page);
    }

    private async Task LoadPopupPageAsync(Chaoguang.Desktop.Cef.CefWebView popupView, string extensionId, string page)
    {
        try
        {
            await popupView.EnsureCoreWebView2Async(environment);
            popupView.CoreWebView2?.Navigate(Cef.CefExtensionEngine.ToVirtualUrl(extensionId, page.TrimStart('/', '\\')));
        }
        catch (Exception ex) { AppLog.Write("CEF-EXT", "加载扩展 popup 失败：" + ex.Message); }
    }


    // 右键工具栏扩展：按 v1.0.3 需求给出网站访问权限、扩展选项、删除、取消固定、管理所有扩展、查看Web权限。
    private async Task ShowExtensionContextMenuAsync(CoreWebView2BrowserExtension extension, FrameworkElement anchor)
    {
        var record = GetExtensionRecord(extension.Id);
        var details = ReadExtensionManifestDetails(record);
        string domain = GetMainDomain(Browser?.CoreWebView2?.Source ?? "");
        string mode = ExtensionAccessMode(extension.Id);
        var menu = new MenuFlyout();

        var siteAccess = new MenuFlyoutSubItem { Text = "网站访问权限", Icon = MenuIcon("\uE72E") };
        void AddAccess(string text, string value, string host)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = mode == value ? MenuIcon("\uE73E") : null };
            item.Click += async (_, _) => await SetExtensionSiteAccessAsync(extension, value, host);
            siteAccess.Items.Add(item);
        }
        AddAccess("仅在单击时允许", "click", domain);
        AddAccess("允许在当前网页使用" + (string.IsNullOrEmpty(domain) ? "" : "（" + domain + "）"), "current", domain);
        AddAccess("允许在所有站点上使用", "all", null);
        menu.Items.Add(siteAccess);

        var options = new MenuFlyoutItem { Text = "扩展选项", Icon = MenuIcon("\uE713"), IsEnabled = !string.IsNullOrWhiteSpace(details.OptionsPage) };
        options.Click += (_, _) => { if (!string.IsNullOrWhiteSpace(details.OptionsPage)) OpenExtensionPageAt(extension.Id, details.OptionsPage); };
        menu.Items.Add(options);

        var remove = new MenuFlyoutItem { Text = "从晁光高速浏览器中删除", Icon = MenuIcon("\uE74D") };
        remove.Click += async (_, _) => await RemoveExtensionAsync(extension);
        menu.Items.Add(remove);

        var unpin = new MenuFlyoutItem { Text = "从工具栏取消固定", Icon = MenuIcon("\uE77A") };
        unpin.Click += async (_, _) =>
        {
            preferences.PinnedExtensions.Remove(extension.Id);
            await SavePreferencesAsync();
            await RefreshExtensionUiAsync();
        };
        menu.Items.Add(unpin);
        menu.Items.Add(new MenuFlyoutSeparator());

        var manage = new MenuFlyoutItem { Text = "管理所有扩展", Icon = MenuIcon("\uE7B8") };
        manage.Click += (_, _) => _ = ShowExtensionsAsync();
        menu.Items.Add(manage);
        var extensionPermissions = new MenuFlyoutItem { Text = "扩展权限与详细信息…", Icon = MenuIcon("\uE72E") };
        extensionPermissions.Click += async (_, _) => await ShowExtensionActionsAsync(extension);
        menu.Items.Add(extensionPermissions);
        var sitePermissions = new MenuFlyoutItem { Text = "站点权限管理…", Icon = MenuIcon("\uE9D3") };
        sitePermissions.Click += (_, _) => _ = ShowPermissionManagerAsync();
        menu.Items.Add(sitePermissions);

        try { menu.ShowAt(anchor); } catch { }
    }

    private async Task RemoveExtensionAsync(CoreWebView2BrowserExtension extension)
    {
        try
        {
            var record = GetExtensionRecord(extension.Id);
            await extension.RemoveAsync();
            preferences.PinnedExtensions.Remove(extension.Id);
            if (record?.Id != null) preferences.PinnedExtensions.Remove(record.Id);
            preferences.ExtensionSiteAccess?.Remove(extension.Id);
            preferences.ExtensionAllowedHosts?.Remove(extension.Id);
            preferences.ExtensionRecords?.RemoveAll(entry => entry.Id == extension.Id ||
                (record?.Id != null && entry.Id == record.Id) ||
                (record?.Folder != null && string.Equals(entry.Folder, record.Folder, StringComparison.OrdinalIgnoreCase)));
            if (preferences.NewTabOverrideId == extension.Id || (record?.Id != null && preferences.NewTabOverrideId == record.Id))
            {
                preferences.NewTabOverrideId = null;
                if (preferences.NewTabMode == "extension") preferences.NewTabMode = "homepage";
            }
            await SavePreferencesAsync();
            if (record?.Folder != null && record.Folder.StartsWith(Path.Combine(appDataPath, "Extensions") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(record.Folder, true); } catch { }
            await RefreshExtensionUiAsync();
            Status.Text = "扩展“" + extension.Name + "”已删除。";
        }
        catch (Exception ex) { await ShowMessageAsync("移除扩展失败", ex.Message); }
    }

    private void OpenExtensionPageAt(string extensionId, string page)
    {
        if (string.IsNullOrWhiteSpace(extensionId) || string.IsNullOrWhiteSpace(page)) return;
        CreateTab(Cef.CefExtensionEngine.ToVirtualUrl(extensionId, page.TrimStart('/', '\\')));
    }

    // 显式打开扩展页面（由扩展浮层/管理页中的按钮触发，区别于工具栏图标左键的浮层行为）。
    private async Task OpenExtensionPageAsync(CoreWebView2BrowserExtension extension, ExtensionRecord record = null)
    {
        record ??= GetExtensionRecord(extension.Id);
        string page = ExtensionPopupPage(ReadExtensionManifestDetails(record), record);
        if (string.IsNullOrWhiteSpace(page)) { await ShowMessageAsync("扩展页面", "该扩展没有声明可打开的主页面。"); return; }
        OpenExtensionPageAt(extension.Id, page);
    }

    private FrameworkElement BuildExtensionRow(CoreWebView2BrowserExtension extension, bool includeDetailsButton = true, Action<CoreWebView2BrowserExtension> showDetails = null)
    {
        var panel = new StackPanel { Spacing = 6, Padding = new Thickness(0, 4, 0, 4) };
        panel.Children.Add(new TextBlock { Text = extension.Name, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = extension.Id, Opacity = 0.6, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        var record = GetExtensionRecord(extension.Id);
        if (includeDetailsButton)
        {
            var detailsLink = new Button { Content = "详细信息与设置…", HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
            detailsLink.Click += (_, _) =>
            {
                if (showDetails != null) showDetails(extension);
                else _ = ShowExtensionActionsAsync(extension);
            };
            panel.Children.Add(detailsLink);
        }
        var controls = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var manageRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var details = ReadExtensionManifestDetails(record);
        var openPage = new Button { Content = "打开插件页面", VerticalAlignment = VerticalAlignment.Center };
        openPage.Click += async (_, _) => await OpenExtensionPageAsync(extension, record);
        actionRow.Children.Add(openPage);
        if (!string.IsNullOrWhiteSpace(details.OptionsPage))
        {
            var options = new Button { Content = "扩展选项", VerticalAlignment = VerticalAlignment.Center };
            options.Click += (_, _) => OpenExtensionPageAt(extension.Id, details.OptionsPage);
            actionRow.Children.Add(options);
        }
        bool updating = false;
        var enabled = new ToggleSwitch { IsOn = extension.IsEnabled, OnContent = "启用", OffContent = "停用", VerticalAlignment = VerticalAlignment.Center };
        enabled.Toggled += async (_, _) =>
        {
            if (updating) return;
            updating = true;
            enabled.IsEnabled = false;
            try { await extension.EnableAsync(enabled.IsOn); await RefreshExtensionUiAsync(); }
            catch (Exception ex) { enabled.IsOn = extension.IsEnabled; await ShowMessageAsync("更新扩展失败", ex.Message); }
            finally { enabled.IsEnabled = true; updating = false; }
        };
        var pin = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { IsChecked = preferences.PinnedExtensions.Contains(extension.Id), Content = preferences.PinnedExtensions.Contains(extension.Id) ? "已固定" : "固定到工具栏", VerticalAlignment = VerticalAlignment.Center };
        pin.Click += async (_, _) =>
        {
            bool wanted = pin.IsChecked == true;
            if (wanted) { if (!preferences.PinnedExtensions.Contains(extension.Id)) preferences.PinnedExtensions.Add(extension.Id); }
            else preferences.PinnedExtensions.Remove(extension.Id);
            pin.Content = wanted ? "已固定" : "固定到工具栏";
            await SavePreferencesAsync();
            await RefreshExtensionUiAsync();
        };
        manageRow.Children.Add(enabled);
        manageRow.Children.Add(pin);
        if (record != null && !string.IsNullOrWhiteSpace(record.NewTabPage))
        {
            var useAsNewTab = new Button { Content = preferences.NewTabMode == "extension" && preferences.NewTabOverrideId == extension.Id ? "新标签页：使用中" : "设为新标签页", VerticalAlignment = VerticalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(useAsNewTab, "use-as-newtab-" + extension.Id);
            useAsNewTab.Click += async (_, _) =>
            {
                preferences.NewTabMode = "extension";
                preferences.NewTabOverrideId = extension.Id;
                useAsNewTab.Content = "新标签页：使用中";
                await SavePreferencesAsync();
                await RefreshExtensionUiAsync();
                Status.Text = "新标签页已改为由扩展“" + extension.Name + "”控制。";
            };
            manageRow.Children.Add(useAsNewTab);
        }
        var remove = new Button { Content = record?.BuiltIn == true ? "内置扩展" : "移除", IsEnabled = record?.BuiltIn != true, VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(remove, "remove-extension-" + extension.Id);
        bool confirming = false;
        remove.Click += async (_, _) =>
        {
            if (!confirming) { confirming = true; remove.Content = "确认移除"; return; }
            remove.IsEnabled = false;
            await RemoveExtensionAsync(extension);
            remove.Content = "已移除";
        };
        manageRow.Children.Add(remove);
        controls.Children.Add(actionRow);
        controls.Children.Add(manageRow);
        panel.Children.Add(controls);
        return panel;
    }

    private const string CefKernelNote =
        "本浏览器基于独立 Chromium 内核（CefSharp / Chromium Embedded Framework，完全不依赖 WebView2 或系统 Edge）。已实现 CRX 解包、content_scripts 注入、chrome-extension:// 资源服务与常用 chrome.* API；以下项目受 CEF 平台能力限制。";

    private static FrameworkElement BuildExtensionInfoRow(string label, string value, string tooltip = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock { Text = label + "：", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, MinWidth = 112, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(new TextBlock { Text = value ?? "", TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            var help = new Button
            {
                Content = "?",
                Width = 20,
                Height = 20,
                MinWidth = 20,
                Padding = new Thickness(0),
                FontSize = 11,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(help, tooltip);
            row.Children.Add(help);
        }
        return row;
    }

    // 「管理扩展」页面中的扩展详细信息：原右键内容整理至此，不可用项均附问号 Tooltip 说明平台限制与替代方案。
    private async Task ShowExtensionActionsAsync(CoreWebView2BrowserExtension extension)
    {
        var record = GetExtensionRecord(extension.Id);
        var details = ReadExtensionManifestDetails(record);
        string domain = GetMainDomain(Browser?.CoreWebView2?.Source ?? "");
        string currentMode = ExtensionAccessMode(extension.Id);
        var panel = new StackPanel { Spacing = 8, MinWidth = 620, Padding = new Thickness(0, 0, 16, 0) };
        panel.Children.Add(new TextBlock { Text = "扩展详细信息", FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(BuildInfoLine("名称", extension.Name));
        panel.Children.Add(BuildInfoLine("ID", extension.Id));
        panel.Children.Add(BuildInfoLine("描述", details.Description));
        panel.Children.Add(BuildInfoLine("版本", details.Version ?? "未知"));
        panel.Children.Add(BuildInfoLine("来源", record?.BuiltIn == true ? "内置扩展" : "本地 CRX"));
        panel.Children.Add(BuildInfoLine("权限", details.Permissions.Count == 0 ? "未声明" : string.Join("\n", details.Permissions.Select(FriendlyPermissionName))));
        var declaredPermissions = details.Permissions.Concat(details.HostPermissions)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (declaredPermissions.Count > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "逐项授权（可撤销 / 重新授予）",
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 0)
            });
            foreach (string permission in declaredPermissions)
            {
                var toggle = new ToggleSwitch
                {
                    IsOn = CefExtensionRuntime.IsPermissionGranted(extension.Id, permission),
                    OnContent = FriendlyPermissionName(permission),
                    OffContent = FriendlyPermissionName(permission) + "（已撤销）",
                    FontSize = 12
                };
                toggle.Toggled += (_, _) => CefExtensionRuntime.SetPermissionGranted(extension.Id, permission, toggle.IsOn);
                panel.Children.Add(toggle);
            }
        }
        panel.Children.Add(BuildExtensionInfoRow(
            "站点访问权限",
            details.HostPermissions.Count == 0 ? "未声明" : string.Join("\n", details.HostPermissions),
            CefKernelNote + "\nCEF 扩展引擎按「访问范围」控制 content_scripts 与扩展资源的注入范围，按主域名生效；也可通过「站点权限管理」修改站点权限规则。"));

        var accessRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var accessCombo = new ComboBox
        {
            Header = "访问范围（可调整）",
            MinWidth = 260,
            ItemsSource = new[]
            {
                "仅在单击时允许",
                "允许在当前网页使用" + (string.IsNullOrEmpty(domain) ? "" : "（" + domain + "）"),
                "允许在所有站点上使用"
            },
            SelectedIndex = currentMode == "click" ? 0 : currentMode == "current" ? 1 : 2
        };
        accessCombo.SelectionChanged += async (_, _) =>
        {
            string selected = accessCombo.SelectedIndex switch { 0 => "click", 1 => "current", _ => "all" };
            await SetExtensionSiteAccessAsync(extension, selected, selected == "all" ? null : domain);
        };
        var accessHelp = new Button
        {
            Content = "?",
            Width = 20,
            Height = 20,
            MinWidth = 20,
            Padding = new Thickness(0),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 6),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0)
        };
        ToolTipService.SetToolTip(accessHelp, CefKernelNote + "\n「仅在单击时允许」与「允许在当前网页使用」会在切换离开该主域名时自动停用扩展；「允许在所有站点上使用」则保持启用。");
        accessRow.Children.Add(accessCombo);
        accessRow.Children.Add(accessHelp);
        panel.Children.Add(accessRow);

        var webPerms = new Button { Content = "查看／调整 Web 权限…", HorizontalAlignment = HorizontalAlignment.Left };
        webPerms.Click += async (_, _) =>
        {
            try { detailsDialog?.Hide(); } catch { }
            RunAfterDialogCloses(() => _ = ShowPermissionManagerAsync());
        };
        panel.Children.Add(webPerms);

        panel.Children.Add(BuildExtensionInfoRow("在 InPrivate 中允许", details.Incognito switch
        {
            "spanning" => "是",
            "split" => "是（独立配置文件）",
            _ => "否"
        }));
        panel.Children.Add(BuildExtensionInfoRow(
            "允许访问文件 URL",
            "否（CEF 扩展不开放 file:// 授权）",
            CefKernelNote + "\nCEF 扩展不提供 Chrome 的 file:// URL 访问授权。替代方案：将本地文件挂在本地 HTTP 服务（如 http://127.0.0.1:8080）后访问，或使用「用户脚本与网址改写」注入本地内容。"));
        panel.Children.Add(BuildExtensionInfoRow(
            "收集错误",
            "否（CEF 无扩展错误收集 API）",
            CefKernelNote + "\nCEF 不提供 Chrome 扩展错误收集 API。替代方案：通过「打开 Web 检查器（开发者工具）」查看控制台错误，或自行 try/catch 上报。"));
        panel.Children.Add(BuildExtensionInfoRow(
            "允许用户脚本",
            preferences.AllowGlobalUserScripts ? "是（全局默认允许）" : "否（已在设置中关闭）",
            CefKernelNote + "\nCEF 扩展不提供 chrome.userScripts API；但浏览器提供默认开启的全局用户脚本注入（文档创建时注入），可在「用户脚本与网址改写」中管理并全局开关。"));
        panel.Children.Add(BuildExtensionInfoRow(
            "检查视图",
            "不可用（CEF 无 chrome://extensions 检查视图）",
            CefKernelNote + "\nCEF 不提供 chrome://extensions 检查视图。替代方案：通过「打开 Web 检查器」调试页面，或在本「管理扩展」页查看详细信息与启停状态。"));
        string backgroundInfo = !string.IsNullOrWhiteSpace(details.ServiceWorker) ? details.ServiceWorker + "（MV3 Service Worker）"
            : !string.IsNullOrWhiteSpace(details.BackgroundPage) ? details.BackgroundPage + "（MV2 background.page）"
            : details.BackgroundScripts.Count > 0 ? string.Join(", ", details.BackgroundScripts) + "（MV2 background.scripts）"
            : "无";
        panel.Children.Add(BuildInfoLine("后台上下文（MV2 / MV3）", backgroundInfo));
        panel.Children.Add(new TextBlock { Text = CefKernelNote, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Microsoft.UI.Colors.LightGray), Margin = new Thickness(0, 6, 0, 2) });
        panel.Children.Add(BuildExtensionRow(extension, includeDetailsButton: false));
        var dialog = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = extension.Name + " · 详细信息",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            CloseButtonText = "关闭"
        };
        detailsDialog = dialog;
        await dialog.ShowAsync();
        detailsDialog = null;
        await RefreshExtensionUiAsync();
    }
    private ContentDialog detailsDialog;

    private async Task ShowExtensionsAsync()
    {
        if (privateMode) { await ShowMessageAsync("隐私窗口", "隐私窗口使用独立配置文件，不启用扩展。"); return; }
        if (Browser?.CoreWebView2 == null) { await ShowMessageAsync("扩展", "浏览器尚未初始化，请稍后再试。"); return; }
        try
        {
            var extensions = (await Browser.CoreWebView2.Profile.GetBrowserExtensionsAsync()).Where(item => !IsBuiltInExtension(item)).ToList();
            var panel = new StackPanel { Spacing = 6, MinWidth = 560 };
            Action<CoreWebView2BrowserExtension> showDetails = null;
            panel.Children.Add(new TextBlock
            {
                Text = "本浏览器使用独立 CEF（Chromium Embedded Framework）内核，已实现 CRX 解包、manifest.json 解析、content_scripts 注入、chrome-extension:// 资源服务与常用 chrome.* API 兼容桥。",
                TextWrapping = TextWrapping.Wrap,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock
            {
                Text = "适用范围：MV2 与 MV3 清单、content_scripts、MV2 background.scripts / background.page、MV3 service_worker 后台上下文、declarativeNetRequest 静态与动态规则、webRequest 请求拦截、扩展页面（popup / options / 新标签页）、web_accessible_resources，以及 chrome.runtime / storage / i18n / tabs / alarms / scripting 等常用 API。",
                TextWrapping = TextWrapping.Wrap,
                Opacity = 0.8
            });
            ContentDialog dialog = null;
            var userScriptsButton = new Button { Content = "打开用户脚本与网址改写…", HorizontalAlignment = HorizontalAlignment.Left };
            userScriptsButton.Click += (_, _) => { dialog?.Hide(); RunAfterDialogCloses(() => _ = ShowUserscriptsAsync()); };
            panel.Children.Add(userScriptsButton);
            if (extensions.Count == 0)
                panel.Children.Add(new TextBlock { Text = "尚未安装第三方扩展，可点击下方“导入 CRX…”。内置“万象星核 NovaBay”已随程序加载。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
            foreach (var extension in extensions)
            {
                panel.Children.Add(BuildExtensionRow(extension, showDetails: item => showDetails?.Invoke(item)));
                panel.Children.Add(new Border { Height = 1, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray), Margin = new Thickness(0, 4, 0, 4) });
            }
            dialog = new ContentDialog
            {
                XamlRoot = PageArea.XamlRoot,
                Title = "管理扩展",
                Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
                PrimaryButtonText = "导入 CRX…",
                SecondaryButtonText = "查看Web权限",
                CloseButtonText = "关闭"
            };
            showDetails = item =>
            {
                dialog.Hide();
                RunAfterDialogCloses(() => _ = ShowExtensionActionsAsync(item));
            };
            dialog.PrimaryButtonClick += (dialogSender, args) =>
            {
                args.Cancel = true;
                dialog.Hide();
                RunAfterDialogCloses(() => { _ = ImportCrxAsync(); });
            };
            dialog.SecondaryButtonClick += (dialogSender, args) =>
            {
                args.Cancel = true;
                dialog.Hide();
                RunAfterDialogCloses(() => _ = ShowPermissionManagerAsync());
            };
            await dialog.ShowAsync();
            await RefreshExtensionUiAsync();
        }
        catch (Exception ex) { await ShowMessageAsync("读取扩展失败", ex.Message); }
    }

    // ---------- 隐私与安全：对话框 ----------
    private async void ShowBlockedAdsDialog()
    {
        var blocks = AdBlocker.RecentBlocks;
        var list = new StackPanel { Spacing = 4, MinWidth = 440 };
        if (blocks.Count == 0) list.Children.Add(new TextBlock { Text = "暂无已阻止记录。浏览含广告的网站后这里会显示。", TextWrapping = TextWrapping.Wrap });
        foreach (var b in blocks.Take(100))
            list.Children.Add(new TextBlock { Text = "[" + b.Kind + "] " + b.Host + "  " + b.At.ToString("HH:mm:ss") + "\n" + b.Url, TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "你阻止的广告（最近 100 条）", Content = new ScrollViewer { Content = list, MaxHeight = 420 }, PrimaryButtonText = "清空记录", CloseButtonText = "关闭" };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) { AdBlocker.ClearRecent(); Status.Text = "已清空阻止记录（保护报告计数保留）。"; }
    }

    private async void ShowProtectionReport()
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 320 };
        panel.Children.Add(new TextBlock { Text = "已阻止广告：" + ProtectionStats.Ads + " 次", FontSize = 15 });
        panel.Children.Add(new TextBlock { Text = "已阻止跟踪器：" + ProtectionStats.Trackers + " 次", FontSize = 15 });
        panel.Children.Add(new TextBlock { Text = "已阻止访问警告页面：" + ProtectionStats.Warnings + " 次", FontSize = 15 });
        panel.Children.Add(new TextBlock { Text = "统计自浏览器安装以来累计，保存于本地。", Opacity = 0.7, FontSize = 12 });
        await new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "保护报告", Content = panel, CloseButtonText = "关闭" }.ShowAsync();
    }

    private async Task ShowClearBrowsingDialog()
    {
        var range = new ComboBox { Header = "时间范围", ItemsSource = new[] { "过去 15 分钟", "过去 1 小时", "过去 24 小时", "过去 7 天", "过去 1 个月" }, SelectedIndex = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
        var hist = new CheckBox { Content = "浏览历史记录", IsChecked = true };
        var cookies = new CheckBox { Content = "Cookie 和网站数据", IsChecked = true };
        var cache = new CheckBox { Content = "缓存的图像和文件", IsChecked = true };
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = "选择要清除的时间范围与数据类型。", Opacity = 0.8, FontSize = 12, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(range); panel.Children.Add(hist); panel.Children.Add(cookies); panel.Children.Add(cache);
        var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "清除浏览数据", Content = panel, PrimaryButtonText = "清除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (Browser?.CoreWebView2 == null) return;
        var kinds = (CoreWebView2BrowsingDataKinds)0;
        if (hist.IsChecked == true) kinds |= CoreWebView2BrowsingDataKinds.BrowsingHistory;
        if (cookies.IsChecked == true) kinds |= CoreWebView2BrowsingDataKinds.Cookies;
        if (cache.IsChecked == true) kinds |= CoreWebView2BrowsingDataKinds.DiskCache;
        if ((int)kinds == 0) { Status.Text = "未选择要清除的数据。"; return; }
        DateTime end = DateTime.Now;
        DateTime start = range.SelectedIndex switch { 0 => end.AddMinutes(-15), 1 => end.AddHours(-1), 2 => end.AddHours(-24), 3 => end.AddDays(-7), _ => end.AddMonths(-1) };
        try
        {
            await Browser.CoreWebView2.Profile.ClearBrowsingDataAsync(kinds, start, end);
            if (hist.IsChecked == true)
            {
                history.RemoveAll(item => item.Visited >= start && item.Visited <= end);
                await SaveListAsync("history.json", history);
            }
            Status.Text = "已清除所选浏览数据（" + range.SelectedItem + (cache.IsChecked == true ? "；缓存为全量清理" : "") + "）。";
        }
        catch (Exception ex) { await ShowMessageAsync("清除失败", ex.Message); }
    }

    // ---------- 密码管理器：对话框 ----------
    private async Task<bool> TryHelloAsync()
    {
        try
        {
            var availability = await Windows.Security.Credentials.UI.UserConsentVerifier.CheckAvailabilityAsync();
            if (availability != Windows.Security.Credentials.UI.UserConsentVerifierAvailability.Available) return false;
            var result = await Windows.Security.Credentials.UI.UserConsentVerifier.RequestVerificationAsync("验证以查看密码");
            return result == Windows.Security.Credentials.UI.UserConsentVerificationResult.Verified;
        }
        catch { return false; }
    }

    private async Task ExportKeyAsync()
    {
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "chaoguang-vault-key" };
            picker.FileTypeChoices.Add("随机密钥文件", new List<string> { ".xll" });
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            int n = PasswordVault.ExportKeyFile(file.Path);
            await ShowMessageAsync("密钥已导出", "已导出非明文随机密钥文件（" + n + " 字节）：\n" + file.Path + "\n\n请妥善保管；这是锁定后恢复查看的唯一凭证，切勿泄露。");
        }
        catch (Exception ex) { await ShowMessageAsync("导出失败", ex.Message); }
    }

    private async Task<bool> ImportKeyAsync()
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".xll");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var file = await picker.PickSingleFileAsync();
            if (file == null) return false;
            if (PasswordVault.ImportKeyFile(file.Path)) { Status.Text = "已导入密钥文件，密码管理器已解锁。"; return true; }
            await ShowMessageAsync("导入失败", "密钥文件无效或与当前密码库不匹配。");
            return false;
        }
        catch (Exception ex) { await ShowMessageAsync("导入失败", ex.Message); return false; }
    }

    private async Task<bool> EnsureVaultUnlockedAsync()
    {
        if (PasswordVault.IsUnlocked) return true;
        if (PasswordVault.IsLocked)
        {
            var d = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "密码管理器已锁定", Content = new TextBlock { Text = "连续输错主密码 5 次，已锁定无法查看。请导入密钥 .xll 文件才能再次查看。", TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = "导入密钥文件…", CloseButtonText = "取消" };
            if (await d.ShowAsync() != ContentDialogResult.Primary) return false;
            return await ImportKeyAsync();
        }
        if (preferences.HelloForVault && await TryHelloAsync()) return true;
        while (true)
        {
            var box = new PasswordBox { Header = "主密码", PlaceholderText = "输入主密码" };
            var d = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "解锁密码管理器", Content = box, PrimaryButtonText = "解锁", CloseButtonText = "取消" };
            if (await d.ShowAsync() != ContentDialogResult.Primary) return false;
            var outcome = PasswordVault.Unlock(box.Password);
            if (outcome == UnlockOutcome.Success) return true;
            if (outcome == UnlockOutcome.Locked) { await ShowMessageAsync("已锁定", "密码错误次数过多，已锁定。请重新打开密码管理器并导入密钥文件。"); return false; }
            await ShowMessageAsync("密码错误", "主密码错误，还可尝试 " + Math.Max(0, 5 - PasswordVault.FailedAttempts) + " 次。");
        }
    }

    private async Task<bool> VerifyVaultAccessAsync()
    {
        if (preferences.HelloForVault && await TryHelloAsync()) return true;
        var box = new PasswordBox { Header = "请输入主密码以查看", PlaceholderText = "主密码" };
        var d = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "验证身份", Content = box, PrimaryButtonText = "查看", CloseButtonText = "取消" };
        if (await d.ShowAsync() != ContentDialogResult.Primary) return false;
        var outcome = PasswordVault.Unlock(box.Password);
        if (outcome == UnlockOutcome.Success) return true;
        if (outcome == UnlockOutcome.Locked) await ShowMessageAsync("已锁定", "密码错误次数过多，已锁定。请导入密钥文件后才能再次查看。");
        else await ShowMessageAsync("密码错误", "主密码错误。");
        return false;
    }

    private async Task SetupVaultAsync()
    {
        var pw = new PasswordBox { Header = "设置主密码", PlaceholderText = "至少 6 位" };
        var pw2 = new PasswordBox { Header = "重复输入主密码" };
        var info = new TextBlock { Text = "首次使用需设置主密码，并导出一份非明文随机密钥文件（.xll）。日后忘记密码或连续输错 5 次锁定时，需要导入该密钥文件才能再次查看。", TextWrapping = TextWrapping.Wrap, Opacity = 0.8, FontSize = 12 };
        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(info); panel.Children.Add(pw); panel.Children.Add(pw2);
        while (true)
        {
            var dialog = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = "创建密码管理器", Content = panel, PrimaryButtonText = "创建并导出密钥", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if ((pw.Password ?? "").Length < 6) { await ShowMessageAsync("密码太短", "主密码至少需要 6 个字符。"); continue; }
            if (pw.Password != pw2.Password) { await ShowMessageAsync("两次不一致", "两次输入的主密码不一致。"); continue; }
            try { PasswordVault.Setup(pw.Password); } catch (Exception ex) { await ShowMessageAsync("创建失败", ex.Message); return; }
            break;
        }
        await ExportKeyAsync();
        await ShowMessageAsync("密码管理器已创建", "主密码已设置，密钥文件已导出。请妥善保管 .xll 文件。现在浏览登录页面时会自动填充并提示保存密码。");
    }

    private async Task ShowPasswordManagerAsync()
    {
        if (!PasswordVault.HasVault) { await SetupVaultAsync(); return; }
        if (!await EnsureVaultUnlockedAsync()) return;

        var panel = new StackPanel { Spacing = 10, MinWidth = 480 };
        var listPanel = new StackPanel { Spacing = 6 };
        var searchBox = new TextBox { PlaceholderText = "搜索网站或账号…" };
        void Refresh()
        {
            listPanel.Children.Clear();
            IEnumerable<VaultEntry> entries = PasswordVault.GetEntries();
            string q = searchBox.Text ?? "";
            if (!string.IsNullOrWhiteSpace(q))
                entries = entries.Where(e => (e.Site ?? "").Contains(q, StringComparison.OrdinalIgnoreCase) || (e.Username ?? "").Contains(q, StringComparison.OrdinalIgnoreCase));
            var shown = entries.OrderBy(e => e.Site).ToList();
            if (shown.Count == 0) listPanel.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(q) ? "暂无已保存的密码。" : "没有匹配的条目。", Opacity = 0.7 });
            foreach (var en in shown)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(new TextBlock { Text = en.Site + "  ·  " + en.Username, VerticalAlignment = VerticalAlignment.Center, Width = 260, TextTrimming = TextTrimming.CharacterEllipsis });
                var pwd = new TextBlock { Text = "••••••", VerticalAlignment = VerticalAlignment.Center, Width = 90 };
                var show = new Button { Content = "显示" };
                show.Click += async (_, _) => { if (await VerifyVaultAccessAsync()) pwd.Text = en.Password; };
                var copy = new Button { Content = "复制" };
                copy.Click += async (_, _) => { if (await VerifyVaultAccessAsync()) { var dp = new Windows.ApplicationModel.DataTransfer.DataPackage(); dp.SetText(en.Password); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp); Status.Text = "密码已复制到剪贴板。"; } };
                var del = new Button { Content = "删除" };
                del.Click += (_, _) => { PasswordVault.Delete(en.Id); Refresh(); Status.Text = "已删除密码条目。"; };
                row.Children.Add(show); row.Children.Add(pwd); row.Children.Add(copy); row.Children.Add(del);
                listPanel.Children.Add(row);
            }
        }
        Refresh();

        var addSite = new TextBox { Header = "网站（域名，如 example.com）", PlaceholderText = "example.com" };
        var addUser = new TextBox { Header = "账号" };
        var addPass = new PasswordBox { Header = "密码" };
        var genBtn = new Button { Content = "生成强密码", VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8, 0, 0, 4) };
        genBtn.Click += (_, _) =>
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789!@#$%^&*?-_=+";
            var sb = new System.Text.StringBuilder(16);
            for (int i = 0; i < 16; i++) sb.Append(chars[Random.Shared.Next(chars.Length)]);
            addPass.Password = sb.ToString();
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(addPass.Password);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            }
            catch { }
            Status.Text = "已生成 16 位强密码并填入，同时复制到剪贴板。";
        };
        var passGrid = new Grid();
        passGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        passGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(addPass, 0); Grid.SetColumn(genBtn, 1);
        passGrid.Children.Add(addPass); passGrid.Children.Add(genBtn);

        var addBtn = new Button { Content = "添加 / 更新密码" };
        addBtn.Click += async (_, _) =>
        {
            var site = (addSite.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(site) || string.IsNullOrEmpty(addPass.Password)) { await ShowMessageAsync("无法保存", "请填写网站和密码。"); return; }
            PasswordVault.AddOrUpdate(new VaultEntry { Site = site, Username = (addUser.Text ?? "").Trim(), Password = addPass.Password });
            addSite.Text = ""; addUser.Text = ""; addPass.Password = ""; Refresh(); Status.Text = "密码已保存。";
        };
        var exportKey = new Button { Content = "导出密钥文件（.xll）" };
        exportKey.Click += async (_, _) => await ExportKeyAsync();
        var importKey = new Button { Content = "导入密钥文件（.xll）" };
        importKey.Click += async (_, _) => { await ImportKeyAsync(); Refresh(); };
        var importCsv = new Button { Content = "从 CSV 导入（Edge / Chrome：name,url,username,password）" };
        importCsv.Click += async (_, _) => { string msg = await ImportPasswordCsvAsync(); Refresh(); await ShowMessageAsync("CSV 导入", msg); };
        var lockNow = new Button { Content = "立即锁定" };
        lockNow.Click += (_, _) => { PasswordVault.Lock(); Status.Text = "密码管理器已锁定。"; };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(exportKey); actions.Children.Add(importKey); actions.Children.Add(lockNow);

        searchBox.TextChanged += (_, _) => Refresh();

        panel.Children.Add(new TextBlock { Text = "已保存的密码", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(searchBox);
        panel.Children.Add(new ScrollViewer { Content = listPanel, MaxHeight = 220 });
        panel.Children.Add(new TextBlock { Text = "添加新密码", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(addSite); panel.Children.Add(addUser); panel.Children.Add(passGrid); panel.Children.Add(addBtn);
        panel.Children.Add(new TextBlock { Text = "导入 / 导出 / 锁定", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) });
        panel.Children.Add(actions); panel.Children.Add(importCsv);
        await MakeDialog("密码管理器", new ScrollViewer { Content = panel, MaxHeight = 640 }, 520, 640).ShowAsync();
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        try { await new ContentDialog { XamlRoot = PageArea.XamlRoot ?? Tabs.XamlRoot, Title = title, Content = message, CloseButtonText = "确定" }.ShowAsync(); }
        catch { }
    }
}
