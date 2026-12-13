using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Core;
using Windows.Data.Json;
using Windows.Storage;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;

namespace App3
{
    public sealed partial class MainPage : Page
    {
        private string initialUrl = "about:blank";
        private bool tabsInitialized;
        private bool hasInitialUrl;
        private bool sessionReady;
        private bool closing;
        private string lastSavedJson;
        private readonly List<JsonObject> closedTabs = new List<JsonObject>();
        private readonly SemaphoreSlim dialogLock = new SemaphoreSlim(1, 1);
        private readonly DispatcherTimer sessionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        private const string SessionFileName = "tab-session.json";

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            hasInitialUrl = !string.IsNullOrWhiteSpace(e.Parameter as string);
            initialUrl = hasInitialUrl ? App.ResolveNavigation((string)e.Parameter) : "about:blank";
        }

        public static MainPage Browser => (Window.Current.Content as Frame)?.Content as MainPage;
        public TabViewItem SelectedTab => MicrosoftEdge.SelectedItem as TabViewItem;

        public Task ClearBrowsingDataAsync() => ((App)Application.Current).ClearBrowsingDataAsync();

        public async Task InstallBrowserExtensionAsync(string folderPath)
        {
            var web = MicrosoftEdge.TabItems.OfType<TabViewItem>()
                .Select(tab => (tab.Content as Frame)?.Content as WebPage2)
                .FirstOrDefault(page => page?.CoreForExtensions != null);
            if (web == null) throw new InvalidOperationException("请先打开一个 Chromium 标签页后再安装扩展。");
            await web.CoreForExtensions.Profile.AddBrowserExtensionAsync(folderPath);
        }

        public Task OpenPrivacyTabAsync()
        {
            OpenTab("about:blank");
            return Task.CompletedTask;
        }

        public MainPage()
        {
            InitializeComponent();
            SetTitleBar();
            sessionTimer.Tick += (s, e) => SaveSession();
            Application.Current.Suspending += SaveOnSuspending;
            Window.Current.VisibilityChanged += (s, e) => { if (!e.Visible) SaveSession(); };
            Window.Current.Closed += (s, e) => SaveSession();
        }

        public void SetTitleBar()
        {
            CoreApplication.GetCurrentView().TitleBar.ExtendViewIntoTitleBar = true;
            var titleBar = ApplicationView.GetForCurrentView().TitleBar;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            Window.Current.SetTitleBar(AppTitleBar);
        }

        public async void TabView_Loaded(object sender, RoutedEventArgs e)
        {
            if (tabsInitialized) return;
            tabsInitialized = true;
            SizeChanged += (s, args) => ((App)Application.Current).WebViewHeight = (int)args.NewSize.Height;
            ((App)Application.Current).WebViewHeight = (int)ActualHeight;
            try
            {
                JsonObject saved = ReadSession();
                if (saved != null)
                {
                    var undo = saved.GetNamedArray("closedTabs", new JsonArray());
                    foreach (var item in undo.Skip(Math.Max(0, undo.Count - 20)))
                        closedTabs.Add(ValidateTab(item.GetObject()));
                    var tabs = saved.GetNamedArray("tabs");
                    // Validate all records before changing the live tabs.
                    var records = tabs.Select(t => ValidateTab(t.GetObject())).OrderBy(t => t.GetNamedNumber("order")).ToList();
                    if (records.Count > 0)
                    {
                        await dialogLock.WaitAsync();
                        try
                        {
                            var dialog = new ContentDialog
                            {
                                Title = "恢复上次标签会话？",
                                Content = "上次保存了 " + records.Count + " 个标签，是否恢复？",
                                PrimaryButtonText = "恢复",
                                CloseButtonText = "开始新会话",
                                DefaultButton = ContentDialogButton.Primary
                            };
                            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                            {
                                foreach (var record in records) RestoreTab(record, false);
                                int selected = (int)saved.GetNamedNumber("selectedIndex", 0);
                                MicrosoftEdge.SelectedIndex = Math.Max(0, Math.Min(selected, MicrosoftEdge.TabItems.Count - 1));
                            }
                        }
                        finally { dialogLock.Release(); }
                    }
                }
            }
            catch (Exception ex) { await ShowErrorAsync("读取或恢复标签会话失败", ex); }
            finally
            {
                if (hasInitialUrl) OpenTab(initialUrl);
                else if (MicrosoftEdge.TabItems.Count == 0) OpenTab("about:blank");
                sessionReady = true;
                SaveSession();
                sessionTimer.Start();
            }
        }

        private JsonObject ReadSession()
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, SessionFileName);
            return File.Exists(path) ? JsonObject.Parse(File.ReadAllText(path)) : null;
        }

        private static JsonObject ValidateTab(JsonObject record)
        {
            string url = record.GetNamedString("url");
            Uri parsed;
            if (!Uri.TryCreate(url, UriKind.Absolute, out parsed)) throw new FormatException("标签地址无效。");
            record.GetNamedString("title");
            record.GetNamedBoolean("pinned");
            double order = record.GetNamedNumber("order");
            if (order < 0 || order != Math.Floor(order) || order > int.MaxValue) throw new FormatException("标签顺序无效。");
            return record;
        }

        private string GetTabUrl(TabViewItem tab)
        {
            // Read each tab's own page, including pages currently retained by an unselected Frame.
            var page = (tab.Content as Frame)?.Content as Page;
            var modern = page?.FindName("EdgeWebView") as WebView2;
            var legacy = page?.FindName("EdgeWebView") as WebView;
            string url = modern?.CoreWebView2?.Source ?? (legacy?.IsLoaded == true ? legacy.Source?.ToString() : null)
                ?? tab.Tag as string ?? "about:blank";
            string title = modern?.CoreWebView2?.DocumentTitle ?? (legacy?.IsLoaded == true ? legacy.DocumentTitle : null);
            if (!string.IsNullOrWhiteSpace(title)) tab.Header = title;
            tab.Tag = url;
            return url;
        }

        private JsonObject CaptureTab(TabViewItem tab)
        {
            string url = GetTabUrl(tab);
            string title = tab.Header as string ?? "新标签页";
            AutomationProperties.SetName(tab, title + (tab.IsClosable ? "" : "，已固定"));
            return new JsonObject
            {
                ["url"] = JsonValue.CreateStringValue(url),
                ["title"] = JsonValue.CreateStringValue(title),
                ["pinned"] = JsonValue.CreateBooleanValue(!tab.IsClosable),
                ["order"] = JsonValue.CreateNumberValue(Math.Max(0, MicrosoftEdge.TabItems.IndexOf(tab)))
            };
        }

        // Small synchronous local writes also complete before explicit Exit/suspension without changing App.
        public void SaveSession()
        {
            if (!sessionReady) return;
            try
            {
                var tabs = new JsonArray();
                foreach (var tab in MicrosoftEdge.TabItems.OfType<TabViewItem>()) tabs.Add(CaptureTab(tab));
                var undo = new JsonArray();
                foreach (var tab in closedTabs) undo.Add(tab);
                string json = new JsonObject
                {
                    ["tabs"] = tabs,
                    ["closedTabs"] = undo,
                    ["selectedIndex"] = JsonValue.CreateNumberValue(MicrosoftEdge.SelectedIndex)
                }.Stringify();
                if (json == lastSavedJson) return;
                string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, SessionFileName);
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, json);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                lastSavedJson = json;
            }
            catch (Exception ex)
            {
                // Avoid repeatedly opening an error dialog on every timer tick; explicit saves still retry.
                sessionTimer.Stop();
                _ = ShowErrorAsync("保存标签会话失败", ex);
            }
        }

        private void SaveOnSuspending(object sender, SuspendingEventArgs e) => SaveSession();

        private async Task ShowErrorAsync(string title, Exception exception)
        {
            await dialogLock.WaitAsync();
            try
            {
                await new ContentDialog { Title = title, Content = exception.Message, CloseButtonText = "确定" }.ShowAsync();
            }
            catch (Exception dialogError) { Debug.WriteLine(title + ": " + exception + "; " + dialogError); }
            finally { dialogLock.Release(); }
        }

        public void TabView_AddButtonClick(TabView sender, object args) => OpenTab("about:blank");
        public void TabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args) => CloseTab(args.Tab);

        public void OpenTab(string url)
        {
            var tab = CreateNewTab(App.ResolveNavigation(url));
            MicrosoftEdge.TabItems.Add(tab);
            MicrosoftEdge.SelectedItem = tab;
            SaveSession();
        }

        private void CloseTab(TabViewItem tab)
        {
            if (tab == null || closing || !MicrosoftEdge.TabItems.Contains(tab)) return;
            if (!tab.IsClosable)
            {
                _ = ShowErrorAsync("无法关闭固定标签", new InvalidOperationException("请先从标签菜单取消固定，再关闭此标签。"));
                return;
            }
            closedTabs.Add(CaptureTab(tab));
            if (closedTabs.Count > 20) closedTabs.RemoveAt(0);
            var content = (tab.Content as Frame)?.Content;
            (content as WebPage2)?.CloseWebView();
            (content as WebPage)?.CloseWebView();
            MicrosoftEdge.TabItems.Remove(tab);
            SaveSession();
            if (MicrosoftEdge.TabItems.Count == 0)
            {
                closing = true;
                sessionTimer.Stop();
                CoreApplication.Exit();
            }
        }

        private void RestoreTab(JsonObject record, bool select)
        {
            var tab = CreateNewTab(record.GetNamedString("url"));
            tab.Header = record.GetNamedString("title");
            tab.IsClosable = !record.GetNamedBoolean("pinned");
            int index = Math.Min((int)record.GetNamedNumber("order"), MicrosoftEdge.TabItems.Count);
            MicrosoftEdge.TabItems.Insert(index, tab);
            if (select) MicrosoftEdge.SelectedItem = tab;
        }

        private void ReopenClosedTab()
        {
            if (closedTabs.Count == 0) return;
            var record = closedTabs[closedTabs.Count - 1];
            RestoreTab(record, true);
            closedTabs.RemoveAt(closedTabs.Count - 1);
            SaveSession();
        }

        private void DuplicateTab(TabViewItem tab)
        {
            if (tab == null) return;
            var copy = CreateNewTab(GetTabUrl(tab));
            copy.Header = tab.Header;
            MicrosoftEdge.TabItems.Insert(MicrosoftEdge.TabItems.IndexOf(tab) + 1, copy);
            MicrosoftEdge.SelectedItem = copy;
            SaveSession();
        }

        public TabViewItem CreateNewTab(string url = "about:blank")
        {
            var tab = new TabViewItem { Header = "新标签页", Tag = url, IsClosable = true };
            var frame = new Frame();
            frame.Navigate((Application.Current as App).WebViewSelected == 0 ? typeof(WebPage2) : typeof(WebPage), url);
            tab.Content = frame;
            AutomationProperties.SetName(tab, "新标签页");
            AutomationProperties.SetHelpText(tab, "右键打开标签菜单，可固定、复制、关闭右侧或恢复已关闭标签。");
            var menu = new MenuFlyout();
            var pin = new MenuFlyoutItem { Text = "固定标签" };
            pin.Click += (s, e) => { tab.IsClosable = !tab.IsClosable; SaveSession(); };
            var duplicate = new MenuFlyoutItem { Text = "复制标签" };
            duplicate.Click += (s, e) => DuplicateTab(tab);
            var closeRight = new MenuFlyoutItem { Text = "关闭右侧标签" };
            closeRight.Click += (s, e) =>
            {
                var right = MicrosoftEdge.TabItems.OfType<TabViewItem>().Skip(MicrosoftEdge.TabItems.IndexOf(tab) + 1).Where(t => t.IsClosable).ToList();
                foreach (var item in right) CloseTab(item);
            };
            var reopen = new MenuFlyoutItem { Text = "重新打开已关闭标签" };
            reopen.Click += (s, e) => ReopenClosedTab();
            menu.Items.Add(pin);
            menu.Items.Add(duplicate);
            menu.Items.Add(closeRight);
            menu.Items.Add(reopen);
            foreach (var item in menu.Items.OfType<MenuFlyoutItem>()) AutomationProperties.SetName(item, item.Text);
            menu.Opening += (s, e) =>
            {
                pin.Text = tab.IsClosable ? "固定标签" : "取消固定";
                AutomationProperties.SetName(pin, pin.Text);
                reopen.IsEnabled = closedTabs.Count > 0;
                closeRight.IsEnabled = MicrosoftEdge.TabItems.OfType<TabViewItem>().Skip(MicrosoftEdge.TabItems.IndexOf(tab) + 1).Any(t => t.IsClosable);
            };
            tab.ContextFlyout = menu;
            return tab;
        }

        public void Settings()
        {
            if (SettingsFrame.Visibility != Visibility.Visible)
            {
                SettingsFrame.Visibility = Visibility.Visible;
                SettingsFrame.Navigate(typeof(Settings), null, new SuppressNavigationTransitionInfo());
                SettingsBackControl.Visibility = Visibility.Visible;
                SettingsFrame.Opacity = 1;
            }
        }

        public void SettingsBack_Click(object sender, RoutedEventArgs e)
        {
            SettingsBackControl.Visibility = Visibility.Collapsed;
            SettingsFrame.Opacity = 0;
            SettingsFrame.Visibility = Visibility.Collapsed;
            SetTitleBar();
        }

        private void NewTabKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            OpenTab("about:blank");
            args.Handled = true;
        }

        private void CloseSelectedTabKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            CloseTab(SelectedTab);
            args.Handled = true;
        }

        private void ReopenKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            ReopenClosedTab();
            args.Handled = true;
        }

        private void DuplicateKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            DuplicateTab(SelectedTab);
            args.Handled = true;
        }

        private void SwitchTabKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            int count = MicrosoftEdge.TabItems.Count;
            int step = sender.Modifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift) ? -1 : 1;
            if (count > 0) MicrosoftEdge.SelectedIndex = (MicrosoftEdge.SelectedIndex + step + count) % count;
            args.Handled = true;
        }

        private void FocusAddressKeyboardAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            try
            {
                var page = (SelectedTab?.Content as Frame)?.Content as Page;
                var method = page?.GetType().GetMethod("FocusAddressBar", Type.EmptyTypes);
                if (method != null) method.Invoke(page, null);
                else
                {
                    var address = page?.FindName("LinkBox") as TextBox;
                    address?.Focus(FocusState.Keyboard);
                    address?.SelectAll();
                }
            }
            catch (Exception ex) { _ = ShowErrorAsync("无法聚焦地址栏", ex); }
            args.Handled = true;
        }
    }
}
