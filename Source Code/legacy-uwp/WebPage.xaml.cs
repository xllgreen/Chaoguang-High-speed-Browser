using System;
using System.Collections.Generic;
using System.Diagnostics;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Navigation;

namespace App3
{
    public sealed partial class WebPage : Page
    {
        private DispatcherTimer Timer;
        private bool isLoaded;
        private bool isClosed;
        private bool LinkTyping;
        private bool WebNavigating;
        private string initialNavigation = "about:blank";
        private readonly HashSet<uint> pendingPermissions = new HashSet<uint>();
        private ContentDialog permissionDialog;

        public static MainPage Browser => (Window.Current.Content as Frame)?.Content as MainPage;

        public WebPage()
        {
            InitializeComponent();
            Collection_Flyout.ShouldConstrainToRootBounds = false;
            History_Flyout.ShouldConstrainToRootBounds = false;
            SizeChanged += Page_SizeChanged;
            UpdateSettings();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (!isLoaded && !isClosed)
                initialNavigation = e.Parameter as string ?? "about:blank";
        }

        private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (isClosed) return;
            SeparateLineDark.X2 = SeparateLineLight.X2 = 10 * ActualWidth;
        }

        private void UpdateSettings()
        {
            if (isClosed) return;
            var app = (App)Application.Current;
            bool light = app.ThemeSelected == 1 || (app.ThemeSelected == 0 && app.RequestedTheme == ApplicationTheme.Light);
            SeparateLineDark.StrokeThickness = light ? 0 : 0.5;
            SeparateLineLight.StrokeThickness = light ? 0.5 : 0;
            CollectionButton.Visibility = app.ShowCollection ? Visibility.Visible : Visibility.Collapsed;
            HistoryButton.Visibility = app.ShowHistory ? Visibility.Visible : Visibility.Collapsed;
            DownloadButton.Visibility = app.ShowDownload ? Visibility.Visible : Visibility.Collapsed;
            FullScreenButton.Visibility = app.ShowFullScreen ? Visibility.Visible : Visibility.Collapsed;
        }
        private void Timer_Tick(object sender, object e)
        {
            if (isClosed) return;
            UpdateSettings();
            // Settings and selected-tab changes have no notification in the existing app.
            UpdateSelectedTab();
        }
        private void UpdateSelectedTab()
        {
            if (isClosed || !isLoaded) return;
            var selectedTab = Browser?.SelectedTab;
            if (selectedTab == null || selectedTab.Content != Frame) return;
            string url = EdgeWebView.Source?.ToString() ?? "about:blank";
            ((App)Application.Current).WebLink = url;
            selectedTab.Header = url == "about:blank" ? "新标签页" :
                string.IsNullOrWhiteSpace(EdgeWebView.DocumentTitle) ? "加载中" : EdgeWebView.DocumentTitle;
        }
        private void UpdateNavigation()
        {
            if (isClosed || !isLoaded) return;
            string url = EdgeWebView.Source?.ToString() ?? "about:blank";
            bool blank = url == "about:blank";
            if (!LinkTyping) LinkBox.Text = blank ? "" : url;
            SearchBox.Margin = blank ? new Thickness(180, 180, 180, 0) : new Thickness(180, -128, 180, 0);
            EdgeWebView.VerticalAlignment = blank ? VerticalAlignment.Top : VerticalAlignment.Stretch;
            if (!blank) SearchBox.Text = "";
            ProgressBar.Margin = new Thickness(0, WebNavigating && !blank ? 46 : 50, 0, 0);
            Button_Back.IsEnabled = EdgeWebView.CanGoBack;
            Button_Forward.IsEnabled = EdgeWebView.CanGoForward;
            UpdateSelectedTab();
        }
        private void WebNavStart(object sender, WebViewNavigationStartingEventArgs args)
        {
            if (isClosed) return;
            CancelPermissions();
            WebNavigating = true;
            ProgressBar.Margin = new Thickness(0, args.Uri?.ToString() == "about:blank" ? 50 : 46, 0, 0);
        }
        private async void WebNavComplete(WebView sender, WebViewNavigationCompletedEventArgs args)
        {
            try
            {
                if (isClosed || !isLoaded) return;
                WebNavigating = false;
                UpdateNavigation();
                string url = args.Uri?.ToString();
                string title = sender.DocumentTitle;
                if (args.IsSuccess && !string.IsNullOrWhiteSpace(url) && url != "about:blank")
                    await ((App)Application.Current).AddHistoryAsync(title, url);
            }
            catch (Exception ex) { Debug.WriteLine("保存 WebView 历史失败: " + ex); }
        }
        private void NavigateInput(string input, bool forceSearch = false)
        {
            if (isClosed || !isLoaded || string.IsNullOrWhiteSpace(input)) return;
            try
            {
                LinkTyping = false;
                EdgeWebView.Navigate(new Uri(App.ResolveNavigation(input, forceSearch)));
            }
            catch (Exception ex) { Debug.WriteLine("导航失败: " + ex); }
        }
        private void LinkToChanging(object sender, RoutedEventArgs e) { if (!isClosed) LinkTyping = true; }
        private void LinkToChanged(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            LinkTyping = false;
            UpdateNavigation();
        }
        private void LinkIME(object sender, TextCompositionStartedEventArgs e) { if (!isClosed) LinkTyping = true; }
        private void LinkChanged(object sender, KeyRoutedEventArgs e)
        {
            if (isClosed || !isLoaded) return;
            LinkTyping = true;
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            if (!string.IsNullOrWhiteSpace(LinkBox.Text)) NavigateInput(LinkBox.Text);
            else { LinkTyping = false; UpdateNavigation(); }
        }
        private void Back(object sender, RoutedEventArgs e)
        {
            if (isClosed || !isLoaded) return;
            try { if (EdgeWebView.CanGoBack) EdgeWebView.GoBack(); }
            catch (Exception ex) { Debug.WriteLine("后退失败: " + ex); }
        }
        private void Forward(object sender, RoutedEventArgs e)
        {
            if (isClosed || !isLoaded) return;
            try { if (EdgeWebView.CanGoForward) EdgeWebView.GoForward(); }
            catch (Exception ex) { Debug.WriteLine("前进失败: " + ex); }
        }
        private void Refresh(object sender, RoutedEventArgs e)
        {
            if (isClosed || !isLoaded) return;
            try { EdgeWebView.Refresh(); }
            catch (Exception ex) { Debug.WriteLine("刷新失败: " + ex); }
        }
        private void Collection(object sender, RoutedEventArgs e)
        {
            if (!isClosed) Collection_Flyout.Content = new Collection();
        }
        private void History(object sender, RoutedEventArgs e)
        {
            if (!isClosed) History_Flyout.Content = new History();
        }
        private void Download(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            (DownloadFrame.Content as Download)?.CloseWebView();
            DownloadFrame.Navigate(typeof(Download), null, new SuppressNavigationTransitionInfo());
            DownloadFrame.Visibility = Visibility.Visible;
            DownloadBackControl.Visibility = Visibility.Visible;
            DownloadFrame.Opacity = 1;
        }
        private void FullScreen(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            var view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode) view.ExitFullScreenMode();
            else view.TryEnterFullScreenMode();
        }
        private void Settings(object sender, RoutedEventArgs e) { if (!isClosed) Browser?.Settings(); }
        private void NewTabRequest(WebView sender, WebViewNewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            if (isClosed || e.Uri == null) return;
            try { Browser?.OpenTab(e.Uri.ToString()); }
            catch (Exception ex) { Debug.WriteLine("打开新标签失败: " + ex); }
        }
        private void FullScreenRequest(WebView sender, object args)
        {
            if (isClosed) return;
            var view = ApplicationView.GetForCurrentView();
            if (sender.ContainsFullScreenElement)
            {
                if (!view.IsFullScreenMode && !view.TryEnterFullScreenMode())
                    _ = App.ShowErrorAsync("网页请求全屏，但当前窗口无法切换到全屏模式。");
            }
            else if (view.IsFullScreenMode)
            {
                view.ExitFullScreenMode();
            }
        }

        private async void WebView_PermissionRequested(WebView sender, WebViewPermissionRequestedEventArgs args)
        {
            uint id = 0;
            bool deferred = false;
            bool allow = false;
            ContentDialog dialog = null;
            try
            {
                var request = args.PermissionRequest;
                if (isClosed || permissionDialog != null) { request.Deny(); return; }
                id = request.Id;
                string site = request.Uri?.GetLeftPart(UriPartial.Authority) ?? "未知网站";
                string permission = request.PermissionType.ToString();
                // UWP WebView uses Defer/DeferredPermissionRequestById, not GetDeferral.
                request.Defer();
                deferred = true;
                pendingPermissions.Add(id);
                dialog = new ContentDialog
                {
                    Title = "网站权限请求",
                    Content = site + " 请求使用权限：" + permission + "。是否允许？",
                    PrimaryButtonText = "允许",
                    CloseButtonText = "拒绝",
                    DefaultButton = ContentDialogButton.Close
                };
                permissionDialog = dialog;
                var result = await dialog.ShowAsync();
                allow = !isClosed && pendingPermissions.Contains(id) && result == ContentDialogResult.Primary;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("网站权限确认失败，默认拒绝: " + ex);
                if (!deferred)
                {
                    try { args.PermissionRequest.Deny(); }
                    catch (Exception denyError) { Debug.WriteLine("拒绝网站权限失败: " + denyError); }
                }
            }
            finally
            {
                if (permissionDialog == dialog) permissionDialog = null;
                // Close/navigation already denies and removes pending requests synchronously.
                if (deferred && pendingPermissions.Remove(id))
                {
                    try
                    {
                        var request = sender.DeferredPermissionRequestById(id);
                        if (allow && !isClosed) request?.Allow();
                        else request?.Deny();
                    }
                    catch (Exception ex) { Debug.WriteLine("完成网站权限请求失败: " + ex); }
                }
            }
        }
        private void CancelPermissions()
        {
            var dialog = permissionDialog;
            permissionDialog = null;
            try { dialog?.Hide(); }
            catch (Exception ex) { Debug.WriteLine("关闭权限对话框失败: " + ex); }
            foreach (uint id in new List<uint>(pendingPermissions))
            {
                pendingPermissions.Remove(id);
                try { EdgeWebView.DeferredPermissionRequestById(id)?.Deny(); }
                catch (Exception ex) { Debug.WriteLine("拒绝待处理权限失败: " + ex); }
            }
        }
        private void SearchChanged(object sender, KeyRoutedEventArgs e)
        {
            if (isClosed || !isLoaded) return;
            if (e.Key == Windows.System.VirtualKey.Enter && EdgeWebView.VerticalAlignment != VerticalAlignment.Stretch)
            {
                e.Handled = true;
                NavigateInput(SearchBox.Text, true);
            }
        }
        public void CloseWebView()
        {
            if (isClosed) return;
            isClosed = true;
            if (Timer != null)
            {
                Timer.Stop();
                Timer.Tick -= Timer_Tick;
                Timer = null;
            }
            SizeChanged -= Page_SizeChanged;
            EdgeWebView.Loaded -= EdgeWebView_Loaded;
            EdgeWebView.NavigationStarting -= WebNavStart;
            EdgeWebView.NavigationCompleted -= WebNavComplete;
            EdgeWebView.NewWindowRequested -= NewTabRequest;
            EdgeWebView.ContainsFullScreenElementChanged -= FullScreenRequest;
            EdgeWebView.PermissionRequested -= WebView_PermissionRequested;
            CancelPermissions();
            (DownloadFrame.Content as Download)?.CloseWebView();
            try { EdgeWebView.Stop(); EdgeWebView.Navigate(new Uri("about:blank")); }
            catch (Exception ex) { Debug.WriteLine("关闭 WebView 失败: " + ex); }
        }
        private void EdgeWebView_Loaded(object sender, RoutedEventArgs e)
        {
            if (isClosed || isLoaded) return;
            isLoaded = true;
            Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            Timer.Tick += Timer_Tick;
            Timer.Start();
            UpdateNavigation();
            NavigateInput(initialNavigation);
        }
        private void DownloadBack_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            (DownloadFrame.Content as Download)?.CloseWebView();
            DownloadBackControl.Visibility = Visibility.Collapsed;
            DownloadFrame.Opacity = 0;
            DownloadFrame.Visibility = Visibility.Collapsed;
        }
    }
}
