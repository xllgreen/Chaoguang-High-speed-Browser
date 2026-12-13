using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.Storage;
using Windows.UI.ViewManagement;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.CustomAttributes;
using System.Collections.ObjectModel;
using static App3.App;
using Windows.UI.Notifications;
using Windows.ApplicationModel.Core;
using Windows.UI.Core;
using Windows.System;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using Windows.Data.Json;
using Microsoft.Web.WebView2.Core;

namespace App3
{
    public class Collection_List
    {
        public string CollectionTitle { get; set; }
        public string CollectionUri { get; set; }
    }
    public class History_List
    {
        public string HistoryTitle { get; set; }
        public string HistoryUri { get; set; }
    }
    public class Download_List : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        private string fileName, uri, resultPath, status;
        private ulong received, total;
        private double speed;
        private bool canPause, paused;
        private void Changed(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
        public string FileName { get => fileName; set { fileName = value; Changed(nameof(FileName)); } }
        public string Uri { get => uri; set { uri = value; Changed(nameof(Uri)); } }
        public string ResultPath { get => resultPath; set { resultPath = value; Changed(nameof(ResultPath)); } }
        public ulong BytesReceived { get => received; set { received = value; Changed(nameof(BytesReceived)); Changed(nameof(DisplayProgress)); } }
        public ulong TotalBytes { get => total; set { total = value; Changed(nameof(TotalBytes)); Changed(nameof(DisplayProgress)); } }
        public double SpeedBytesPerSecond { get => speed; set { speed = value; Changed(nameof(DisplaySpeed)); } }
        public string Status { get => status; set { status = value; Changed(nameof(Status)); } }
        public bool CanPause { get => canPause; set { canPause = value; Changed(nameof(CanPause)); } }
        public bool IsPaused { get => paused; set { paused = value; Changed(nameof(IsPaused)); } }
        public string DisplayProgress => TotalBytes > 0 ? (BytesReceived * 100.0 / TotalBytes).ToString("F1") + "%" : (BytesReceived / 1024.0).ToString("F1") + " KB";
        public string DisplaySpeed => (SpeedBytesPerSecond / 1024.0).ToString("F1") + " KB/s";
    }

    sealed partial class App : Application
    {
        public ObservableCollection<Collection_List> CollectionList { get; } = new ObservableCollection<Collection_List>();
        public ObservableCollection<History_List> HistoryList { get; } = new ObservableCollection<History_List>();
        public ObservableCollection<Download_List> DownloadList { get; } = new ObservableCollection<Download_List>();
        private readonly List<CoreWebView2Profile> activeProfiles = new List<CoreWebView2Profile>();
        private readonly object profileLock = new object();

        public Frame RootFrame;
        DispatcherTimer Timer;
        public string WebLink = "";
        public int ThemeSelected = 0;
        public int WebViewHeight = 0;
        public bool ShowCollection = true;
        public bool ShowHistory = true;
        public bool ShowDownload = true;
        public bool ShowFullScreen = true;
        public int WebViewSelected = 0;
        public string SearchToolLink = "https://cn.bing.com/search?q=";
        private readonly SemaphoreSlim downloadSaveGate = new SemaphoreSlim(1, 1);
        public async Task SaveDownloadsAsync()
        {
            await downloadSaveGate.WaitAsync();
            try
            {
            var json = new JsonArray();
            foreach (var d in DownloadList.Where(x => x.Status != "进行中" && x.Status != "暂停中"))
            {
                var item = new JsonObject();
                item["name"] = JsonValue.CreateStringValue(d.FileName ?? "");
                item["uri"] = JsonValue.CreateStringValue(d.Uri ?? "");
                item["path"] = JsonValue.CreateStringValue(d.ResultPath ?? "");
                item["received"] = JsonValue.CreateNumberValue(d.BytesReceived);
                item["total"] = JsonValue.CreateNumberValue(d.TotalBytes);
                item["status"] = JsonValue.CreateStringValue(d.Status ?? "未知");
                json.Add(item);
            }
            var folder = ApplicationData.Current.LocalFolder;
            var temp = await folder.CreateFileAsync("downloads.json.tmp", CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteTextAsync(temp, json.Stringify());
            await temp.RenameAsync("downloads.json", NameCollisionOption.ReplaceExisting);
            }
            finally { downloadSaveGate.Release(); }
        }
        public async Task LoadDownloadsAsync()
        {
            var item = await ApplicationData.Current.LocalFolder.TryGetItemAsync("downloads.json") as StorageFile;
            if (item == null) return;
            var json = JsonArray.Parse(await FileIO.ReadTextAsync(item));
            DownloadList.Clear();
            foreach (var value in json)
            {
                var entry = value.GetObject();
                DownloadList.Add(new Download_List
                {
                    FileName = entry.GetNamedString("name", "下载文件"),
                    Uri = entry.GetNamedString("uri", ""),
                    ResultPath = entry.GetNamedString("path", ""),
                    BytesReceived = (ulong)Math.Max(0, entry.GetNamedNumber("received", 0)),
                    TotalBytes = (ulong)Math.Max(0, entry.GetNamedNumber("total", 0)),
                    Status = entry.GetNamedString("status", "未知")
                });
            }
        }

        public App()
        {
            this.InitializeComponent();
            this.Suspending += OnSuspending;

            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue App_Theme = (ApplicationDataCompositeValue)LocalSettings.Values["App_Theme"];
            if (App_Theme != null)
            {
                ThemeSelected = (int)App_Theme["App_Theme"];
            }

            Timer = new DispatcherTimer();
            Timer.Interval = new TimeSpan(0, 0, 0, 1, 0);
            Timer.Tick += Timer_Tick;
            Timer.Start();
        }

        private void Timer_Tick(object sender, object e)
        {
            if (ThemeSelected == 0)
            {
                ApplicationViewTitleBar TitleBar = ApplicationView.GetForCurrentView().TitleBar;
                if (App.Current.RequestedTheme == ApplicationTheme.Light)
                {
                    TitleBar.ButtonForegroundColor = Colors.Black;
                    TitleBar.ButtonHoverForegroundColor = Colors.Black;
                    TitleBar.ButtonPressedForegroundColor = Colors.Black;
                    TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
                    TitleBar.ButtonHoverBackgroundColor = Colors.White;
                    TitleBar.ButtonPressedBackgroundColor = Colors.LightGray;
                }
                else if (App.Current.RequestedTheme == ApplicationTheme.Dark)
                {
                    TitleBar.ButtonForegroundColor = Colors.White;
                    TitleBar.ButtonHoverForegroundColor = Colors.White;
                    TitleBar.ButtonPressedForegroundColor = Colors.White;
                    TitleBar.ButtonInactiveForegroundColor = Colors.DarkGray;
                    TitleBar.ButtonHoverBackgroundColor = Colors.Black;
                    TitleBar.ButtonPressedBackgroundColor = Colors.Gray;
                }
            }
        }

        /// <summary>
        /// 在应用程序由最终用户正常启动时进行调用。
        /// 将在启动应用程序以打开特定文件等情况下使用。
        /// </summary>
        /// <param name="e">有关启动请求和过程的详细信息。</param>
        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            EnsureWindow();
            if (RootFrame.Content == null) RootFrame.Navigate(typeof(MainPage), e.Arguments);
            Window.Current.Activate();
        }

        protected override void OnActivated(IActivatedEventArgs args)
        {
            var protocol = args as ProtocolActivatedEventArgs;
            if (protocol == null) { base.OnActivated(args); return; }
            string link = protocol.Uri.ToString();
            const string prefix = "msedge-edge18:";
            if (link.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) link = link.Substring(prefix.Length);
            string target = ResolveNavigation(link);
            if (RootFrame == null)
            {
                RootFrame = Window.Current.Content as Frame ?? new Frame();
                RootFrame.NavigationFailed += OnNavigationFailed;
                GetSettings();
                Window.Current.Content = RootFrame;
                _ = LoadDataAsync();
            }
            var browser = RootFrame.Content as MainPage;
            if (browser == null) RootFrame.Navigate(typeof(MainPage), target);
            else browser.OpenTab(target);
            Window.Current.Activate();
        }

        private void EnsureWindow()
        {
            if (RootFrame != null) return;
            RootFrame = Window.Current.Content as Frame ?? new Frame();
            RootFrame.NavigationFailed += OnNavigationFailed;
            GetSettings();
            Window.Current.Content = RootFrame;
            _ = LoadDataAsync();
        }

        private async Task LoadDataAsync()
        {
            try { await GetCollectionAsync(); await GetHistoryAsync(); await LoadDownloadsAsync(); }
            catch (Exception ex) { await ShowErrorAsync("加载浏览数据失败：" + ex.Message); }
        }

        private void GetSettings()
        {
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue App_Theme = (ApplicationDataCompositeValue)LocalSettings.Values["App_Theme"];
            if (App_Theme != null)
            {
                int ThemeSelected = (int)App_Theme["App_Theme"];
                if (ThemeSelected == 0)
                {
                    RootFrame.RequestedTheme = ElementTheme.Default;
                    ApplicationViewTitleBar TitleBar = ApplicationView.GetForCurrentView().TitleBar;
                    if (App.Current.RequestedTheme == ApplicationTheme.Light)
                    {
                        TitleBar.ButtonForegroundColor = Colors.Black;
                        TitleBar.ButtonHoverForegroundColor = Colors.Black;
                        TitleBar.ButtonPressedForegroundColor = Colors.Black;
                        TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
                        TitleBar.ButtonHoverBackgroundColor = Colors.White;
                        TitleBar.ButtonPressedBackgroundColor = Colors.LightGray;
                    }
                    else if (App.Current.RequestedTheme == ApplicationTheme.Dark)
                    {
                        TitleBar.ButtonForegroundColor = Colors.White;
                        TitleBar.ButtonHoverForegroundColor = Colors.White;
                        TitleBar.ButtonPressedForegroundColor = Colors.White;
                        TitleBar.ButtonInactiveForegroundColor = Colors.DarkGray;
                        TitleBar.ButtonHoverBackgroundColor = Colors.Black;
                        TitleBar.ButtonPressedBackgroundColor = Colors.Gray;
                    }
                }
                else if (ThemeSelected == 1)
                {
                    RootFrame.RequestedTheme = ElementTheme.Light;
                    ApplicationViewTitleBar TitleBar = ApplicationView.GetForCurrentView().TitleBar;
                    TitleBar.ButtonForegroundColor = Colors.Black;
                    TitleBar.ButtonHoverForegroundColor = Colors.Black;
                    TitleBar.ButtonPressedForegroundColor = Colors.Black;
                    TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
                    TitleBar.ButtonHoverBackgroundColor = Colors.White;
                    TitleBar.ButtonPressedBackgroundColor = Colors.LightGray;
                }
                else if (ThemeSelected == 2)
                {
                    RootFrame.RequestedTheme = ElementTheme.Dark;
                    ApplicationViewTitleBar TitleBar = ApplicationView.GetForCurrentView().TitleBar;
                    TitleBar.ButtonForegroundColor = Colors.White;
                    TitleBar.ButtonHoverForegroundColor = Colors.White;
                    TitleBar.ButtonPressedForegroundColor = Colors.White;
                    TitleBar.ButtonInactiveForegroundColor = Colors.DarkGray;
                    TitleBar.ButtonHoverBackgroundColor = Colors.Black;
                    TitleBar.ButtonPressedBackgroundColor = Colors.Gray;
                }
            }

            Windows.Storage.ApplicationDataCompositeValue WebView_Mode = (ApplicationDataCompositeValue)LocalSettings.Values["WebView_Mode"];
            if (WebView_Mode != null)
            {
                WebViewSelected = (int)WebView_Mode["WebView_Mode"];
            }

            Windows.Storage.ApplicationDataCompositeValue ShowCollectionSwitch = (ApplicationDataCompositeValue)LocalSettings.Values["ShowCollectionSwitch"];
            if (ShowCollectionSwitch != null)
            {
                ShowCollection = (bool)ShowCollectionSwitch["ShowCollectionSwitch"];
            }
            Windows.Storage.ApplicationDataCompositeValue ShowHistorySwitch = (ApplicationDataCompositeValue)LocalSettings.Values["ShowHistorySwitch"];
            if (ShowHistorySwitch != null)
            {
                ShowHistory = (bool)ShowHistorySwitch["ShowHistorySwitch"];
            }
            Windows.Storage.ApplicationDataCompositeValue ShowDownloadSwitch = (ApplicationDataCompositeValue)LocalSettings.Values["ShowDownloadSwitch"];
            if (ShowDownloadSwitch != null)
            {
                ShowDownload = (bool)ShowDownloadSwitch["ShowDownloadSwitch"];
            }
            Windows.Storage.ApplicationDataCompositeValue ShowFullScreenSwitch = (ApplicationDataCompositeValue)LocalSettings.Values["ShowFullScreenSwitch"];
            if (ShowFullScreenSwitch != null)
            {
                ShowFullScreen = (bool)ShowFullScreenSwitch["ShowFullScreenSwitch"];
            }

            Windows.Storage.ApplicationDataCompositeValue SearchLink = (ApplicationDataCompositeValue)LocalSettings.Values["SearchLink"];
            if (SearchLink != null)
            {
                SearchToolLink = SearchLink["SearchLink"].ToString();
            }

            // 数据加载由启动流程等待完成。
        }

        private readonly SemaphoreSlim dataGate = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim dialogGate = new SemaphoreSlim(1, 1);
        private List<History_List> historyRecords;
        private const int MaxHistoryRecords = 800;

        public static string ResolveNavigation(string input, bool forceSearch = false)
        {
            string text = (input ?? "").Trim();
            if (text.Length == 0) return "about:blank";
            if (text == "about:blank" && !forceSearch) return text;
            if (text.StartsWith("@")) { forceSearch = true; text = text.Substring(1).Trim(); }
            Uri uri;
            if (!forceSearch)
            {
                if (Uri.TryCreate(text, UriKind.Absolute, out uri) &&
                    (uri.Scheme == "https" || uri.Scheme == "http")) return uri.AbsoluteUri;
                if (!text.Any(char.IsWhiteSpace) && !text.Contains("://") &&
                    (text.Contains(".") || text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)) &&
                    Uri.TryCreate("https://" + text, UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host))
                    return uri.AbsoluteUri;
            }
            return ((App)Current).SearchToolLink + Uri.EscapeDataString(text);
        }

        public void RegisterProfile(CoreWebView2Profile profile)
        {
            if (profile == null) return;
            lock (profileLock) if (!activeProfiles.Contains(profile)) activeProfiles.Add(profile);
        }

        public async Task ClearBrowsingDataAsync()
        {
            List<CoreWebView2Profile> profiles;
            lock (profileLock) profiles = activeProfiles.Distinct().ToList();
            if (profiles.Count == 0) throw new InvalidOperationException("尚无已初始化的 WebView2 配置文件。");
            foreach (var profile in profiles)
                await profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.AllProfile);
        }

        public static async Task ShowErrorAsync(string message)
        {
            Debug.WriteLine(message);
            await dialogGate.WaitAsync();
            try
            {
                await new ContentDialog { Title = "操作未完成", Content = message, CloseButtonText = "确定" }.ShowAsync();
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
            finally { dialogGate.Release(); }
        }

        private static async Task<JsonArray> ReadJsonAsync(string name)
        {
            var item = await ApplicationData.Current.LocalFolder.TryGetItemAsync(name);
            if (item == null) return null;
            return JsonArray.Parse(await FileIO.ReadTextAsync((StorageFile)item));
        }

        private static async Task WriteJsonAsync(string name, JsonArray value)
        {
            var folder = ApplicationData.Current.LocalFolder;
            var temp = await folder.CreateFileAsync(name + ".tmp", CreationCollisionOption.ReplaceExisting);
            await FileIO.WriteTextAsync(temp, value.Stringify());
            await temp.RenameAsync(name, NameCollisionOption.ReplaceExisting);
        }

        private static JsonObject Record(string title, string url)
        {
            var item = new JsonObject();
            item["title"] = JsonValue.CreateStringValue(title ?? "");
            item["url"] = JsonValue.CreateStringValue(url ?? "");
            return item;
        }

        private static async Task<List<Collection_List>> ReadLegacyAsync(string directory, int limit, bool newestFirst)
        {
            var result = new List<Collection_List>();
            var folder = await ApplicationData.Current.LocalFolder.TryGetItemAsync(directory) as StorageFolder;
            if (folder == null) return result;
            var countFile = await folder.TryGetItemAsync(directory + "Count") as StorageFile;
            if (countFile == null) return result;
            int count;
            if (!int.TryParse((await FileIO.ReadTextAsync(countFile)).Trim(), out count) || count < 0)
                throw new InvalidDataException("旧版数据计数无效：" + directory);
            int first = newestFirst ? Math.Max(1, count - limit + 1) : 1;
            for (int i = first; i <= Math.Min(count, newestFirst ? count : limit); i++)
            {
                var file = await folder.TryGetItemAsync(directory + "Title" + i) as StorageFile;
                if (file == null) continue;
                var lines = await FileIO.ReadLinesAsync(file);
                if (lines.Count >= 2)
                    result.Add(new Collection_List { CollectionTitle = lines[0], CollectionUri = lines[1] });
            }
            if (newestFirst) result.Reverse();
            return result;
        }

        public async Task GetCollectionAsync()
        {
            await dataGate.WaitAsync();
            try
            {
                var json = await ReadJsonAsync("collections.json");
                var items = json == null ? await ReadLegacyAsync("Collection", 10000, false) :
                    json.Select(v => v.GetObject()).Select(v => new Collection_List {
                        CollectionTitle = v.GetNamedString("title"), CollectionUri = v.GetNamedString("url") }).ToList();
                if (json == null)
                {
                    var migrated = new JsonArray();
                    foreach (var item in items) migrated.Add(Record(item.CollectionTitle, item.CollectionUri));
                    await WriteJsonAsync("collections.json", migrated);
                }
                CollectionList.Clear();
                foreach (var item in items) CollectionList.Add(item);
            }
            finally { dataGate.Release(); }
        }

        public async Task SaveCollectionAsync(IEnumerable<Collection_List> records)
        {
            var items = records.Select(v => new Collection_List {
                CollectionTitle = v.CollectionTitle, CollectionUri = v.CollectionUri }).ToList();
            if (items.Count > 10000) throw new InvalidDataException("收藏数量不能超过 10000。 ");
            var json = new JsonArray();
            foreach (var item in items) json.Add(Record(item.CollectionTitle, item.CollectionUri));
            await dataGate.WaitAsync();
            try
            {
                await WriteJsonAsync("collections.json", json);
                CollectionList.Clear();
                foreach (var item in items) CollectionList.Add(item);
            }
            finally { dataGate.Release(); }
        }

        private async Task EnsureHistoryAsync()
        {
            if (historyRecords != null) return;
            var json = await ReadJsonAsync("history.json");
            var loaded = json == null ? (await ReadLegacyAsync("History", MaxHistoryRecords, true))
                .Select(v => new History_List { HistoryTitle = v.CollectionTitle, HistoryUri = v.CollectionUri }).ToList() :
                json.Select(v => v.GetObject()).Select(v => new History_List {
                    HistoryTitle = v.GetNamedString("title"), HistoryUri = v.GetNamedString("url") }).Take(MaxHistoryRecords).ToList();
            await WriteHistoryAsync(loaded);
            // 迁移成功后删除旧文件，避免旧记录无限残留。
            var legacy = await ApplicationData.Current.LocalFolder.TryGetItemAsync("History");
            if (legacy != null) await legacy.DeleteAsync(StorageDeleteOption.PermanentDelete);
            historyRecords = loaded;
        }

        private static Task WriteHistoryAsync(IEnumerable<History_List> items)
        {
            var json = new JsonArray();
            foreach (var item in items) json.Add(Record(item.HistoryTitle, item.HistoryUri));
            return WriteJsonAsync("history.json", json);
        }

        private void UpdateHistoryList()
        {
            int selected = 0;
            var value = ApplicationData.Current.LocalSettings.Values["HistoryItems"] as ApplicationDataCompositeValue;
            if (value != null && value.ContainsKey("HistoryItems")) int.TryParse(value["HistoryItems"].ToString(), out selected);
            int[] limits = { 100, 200, 400, 800 };
            int limit = limits[Math.Max(0, Math.Min(3, selected))];
            HistoryList.Clear();
            foreach (var item in historyRecords.Take(limit)) HistoryList.Add(item);
        }

        public async Task GetHistoryAsync()
        {
            await dataGate.WaitAsync();
            try { await EnsureHistoryAsync(); UpdateHistoryList(); }
            finally { dataGate.Release(); }
        }

        public async Task AddHistoryAsync(string title, string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri) || (uri.Scheme != "http" && uri.Scheme != "https")) return;
            await dataGate.WaitAsync();
            try
            {
                await EnsureHistoryAsync();
                var updated = new List<History_List> { new History_List { HistoryTitle = title ?? url, HistoryUri = url } };
                updated.AddRange(historyRecords.Take(MaxHistoryRecords - 1));
                await WriteHistoryAsync(updated);
                historyRecords = updated;
                UpdateHistoryList();
            }
            finally { dataGate.Release(); }
        }

        public async Task ClearHistoryAsync()
        {
            await dataGate.WaitAsync();
            try
            {
                await WriteHistoryAsync(new List<History_List>());
                historyRecords = new List<History_List>();
                HistoryList.Clear();
                var legacy = await ApplicationData.Current.LocalFolder.TryGetItemAsync("History");
                if (legacy != null) await legacy.DeleteAsync(StorageDeleteOption.PermanentDelete);
            }
            finally { dataGate.Release(); }
        }

        /// <summary>
        /// 导航到特定页失败时调用
        /// </summary>
        ///<param name="sender">导航失败的框架</param>
        ///<param name="e">有关导航失败的详细信息</param>
        void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        {
            throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
        }

        /// <summary>
        /// 在将要挂起应用程序执行时调用。  在不知道应用程序
        /// 无需知道应用程序会被终止还是会恢复，
        /// 并让内存内容保持不变。
        /// </summary>
        /// <param name="sender">挂起的请求的源。</param>
        /// <param name="e">有关挂起请求的详细信息。</param>
        private async void OnSuspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                await dataGate.WaitAsync();
                dataGate.Release();
            }
            catch (Exception ex) { Debug.WriteLine("等待浏览数据保存失败: " + ex); }
            finally { deferral.Complete(); }
        }
    }
}
