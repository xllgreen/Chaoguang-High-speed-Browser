using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.IO.Compression;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.AccessCache;
using Windows.System;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Navigation;

namespace App3
{
    public sealed partial class WebPage2 : Page
    {
        private DispatcherTimer Timer;
        private CoreWebView2 core;
        private bool isLoaded;
        private bool initializationStarted;
        private bool isClosed;
        private bool LinkTyping;
        private bool WebNavigating;
        private string initialNavigation = "about:blank";
        private int zoomPercent = 100;
        private int documentVersion;
        private bool zoomBusy;
        private bool printBusy;
        private bool dialogOpen;
        private bool certificateEventsAvailable;
        private bool certificateError;
        private static readonly SemaphoreSlim logGate = new SemaphoreSlim(1, 1);

        public static MainPage Browser => (Window.Current.Content as Frame)?.Content as MainPage;
        public CoreWebView2 CoreForExtensions => isClosed ? null : core;

        public WebPage2()
        {
            InitializeComponent();
            AddZoomShortcut(187, VirtualKeyModifiers.Control);
            AddZoomShortcut(187, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift);
            AddZoomShortcut(189, VirtualKeyModifiers.Control);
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
            if (isClosed || core == null) return;
            var selectedTab = Browser?.SelectedTab;
            if (selectedTab == null || selectedTab.Content != Frame) return;
            string url = core.Source ?? "about:blank";
            ((App)Application.Current).WebLink = url;
            selectedTab.Header = url == "about:blank" ? "新标签页" :
                string.IsNullOrWhiteSpace(core.DocumentTitle) ? "加载中" : core.DocumentTitle;
        }

        private void UpdateNavigation()
        {
            if (isClosed || core == null) return;
            string url = core.Source ?? "about:blank";
            bool blank = url == "about:blank";
            if (!LinkTyping) LinkBox.Text = blank ? "" : url;
            NewTabPage.Visibility = blank ? Visibility.Visible : Visibility.Collapsed;
            EdgeWebView.Visibility = blank ? Visibility.Collapsed : Visibility.Visible;
            if (!blank) SearchBox.Text = "";
            ProgressBar.Visibility = WebNavigating && !blank ? Visibility.Visible : Visibility.Collapsed;
            UpdateSecurityStatus(url);
            Button_Back.IsEnabled = core.CanGoBack;
            Button_Forward.IsEnabled = core.CanGoForward;
            UpdateSelectedTab();
        }

        private void CoreWebView2_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (isClosed || core == null) return;
            if (!IsWebUri(args.Uri) && args.Uri != "about:blank")
            {
                args.Cancel = true;
                _ = ConfirmExternalUriAsync(args.Uri, args.IsUserInitiated);
                return;
            }
            if (args.Uri == "about:blank" && Browser?.SelectedTab?.Content == Frame &&
                (NewTabPage.Visibility != Visibility.Visible || !string.IsNullOrWhiteSpace(LinkBox.Text)))
            {
                args.Cancel = true;
                ActionStatus.Text = "已拦截网页重定向至空白页；请使用新标签页按钮打开空白页。";
                return;
            }
            documentVersion++;
            zoomPercent = 100;
            ZoomResetButton.Content = "100%";
            certificateError = false;
            WebNavigating = true;
            ProgressBar.Visibility = args.Uri == "about:blank" ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void CoreWebView2_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            try
            {
                if (isClosed || core == null) return;
                WebNavigating = false;
                UpdateNavigation();
                string url = sender.Source;
                string title = sender.DocumentTitle;
                if (args.IsSuccess && !string.IsNullOrWhiteSpace(url) && url != "about:blank")
                    await ((App)Application.Current).AddHistoryAsync(title, url);
            }
            catch (Exception ex) { Debug.WriteLine("保存 WebView2 历史失败: " + ex); }
        }

        private void CoreWebView2_SourceChanged(CoreWebView2 sender, CoreWebView2SourceChangedEventArgs args) => UpdateNavigation();
        private void CoreWebView2_DocumentTitleChanged(CoreWebView2 sender, object args) => UpdateSelectedTab();
        private void CoreWebView2_HistoryChanged(CoreWebView2 sender, object args) => UpdateNavigation();

        private void NavigateInput(string input, bool forceSearch = false)
        {
            if (isClosed || core == null || string.IsNullOrWhiteSpace(input)) return;
            try
            {
                CloseDownloadDialog();
                LinkTyping = false;
                core.Navigate(App.ResolveNavigation(input, forceSearch));
            }
            catch (Exception ex) { Debug.WriteLine("导航失败: " + ex); }
        }

        private void CloseDownloadDialog()
        {
            if (isClosed || core == null) return;
            try { core.CloseDefaultDownloadDialog(); }
            catch (Exception ex) { Debug.WriteLine("关闭下载面板失败: " + ex); }
        }

        private void LinkToChanging(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            CloseDownloadDialog();
            LinkTyping = true;
        }
        private void LinkToChanged(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            LinkTyping = false;
            UpdateNavigation();
        }
        private void LinkIME(object sender, TextCompositionStartedEventArgs e)
        {
            if (isClosed) return;
            CloseDownloadDialog();
            LinkTyping = true;
        }
        private void LinkChanged(object sender, KeyRoutedEventArgs e)
        {
            if (isClosed || core == null) return;
            LinkTyping = true;
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            if (!string.IsNullOrWhiteSpace(LinkBox.Text)) NavigateInput(LinkBox.Text);
            else { LinkTyping = false; UpdateNavigation(); }
        }

        private void Back(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null) return;
            try { CloseDownloadDialog(); if (core.CanGoBack) core.GoBack(); }
            catch (Exception ex) { Debug.WriteLine("后退失败: " + ex); }
        }
        private void Forward(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null) return;
            try { CloseDownloadDialog(); if (core.CanGoForward) core.GoForward(); }
            catch (Exception ex) { Debug.WriteLine("前进失败: " + ex); }
        }
        private void Refresh(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null) return;
            try { CloseDownloadDialog(); core.Reload(); }
            catch (Exception ex) { Debug.WriteLine("刷新失败: " + ex); }
        }
        private void Collection(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            CloseDownloadDialog();
            Collection_Flyout.Content = new Collection();
        }
        private void History(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            CloseDownloadDialog();
            History_Flyout.Content = new History();
        }
        private async void Download(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            try { await new ContentDialog { Title = "下载任务", Content = new App3.Download(), CloseButtonText = "关闭", MaxWidth = 800 }.ShowAsync(); }
            catch (Exception ex) { Debug.WriteLine("打开下载中心失败: " + ex); }
        }
        private void FullScreen(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            var view = ApplicationView.GetForCurrentView();
            if (view.IsFullScreenMode)
            {
                view.ExitFullScreenMode();
                return;
            }
            if (!view.TryEnterFullScreenMode())
            {
                _ = App.ShowErrorAsync("当前窗口无法进入全屏模式。");
            }
        }
        private void Settings(object sender, RoutedEventArgs e)
        {
            if (!isClosed) { CloseDownloadDialog(); Browser?.Settings(); }
        }
        private void CoreWebView2_NewWindowRequested(CoreWebView2 sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            args.Handled = true;
            if (isClosed || core == null) return;
            try
            {
                if (IsWebUri(args.Uri)) Browser?.OpenTab(args.Uri);
                else if (args.Uri == "about:blank") Browser?.OpenTab("about:blank");
                else _ = ConfirmExternalUriAsync(args.Uri, args.IsUserInitiated);
            }
            catch (Exception ex) { Debug.WriteLine("打开新标签失败: " + ex); }
        }
        private void SearchChanged(object sender, KeyRoutedEventArgs e)
        {
            if (isClosed || core == null) return;
            if (e.Key == Windows.System.VirtualKey.Enter && NewTabPage.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                NavigateInput(SearchBox.Text, true);
            }
        }

        private static bool IsWebUri(string value)
        {
            Uri uri;
            return Uri.TryCreate(value, UriKind.Absolute, out uri) &&
                (uri.Scheme == "http" || uri.Scheme == "https") && !string.IsNullOrEmpty(uri.Host);
        }

        private void UpdateSecurityStatus(string url)
        {
            if (certificateError)
            {
                SecurityStatus.Text = "证书验证失败：已阻止请求，不允许忽略证书错误。";
                return;
            }
            Uri uri;
            if (!IsWebUri(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri))
            {
                SecurityStatus.Text = "空白页";
                return;
            }
            SecurityStatus.Text = uri.Scheme == "https"
                ? "HTTPS · " + uri.IdnHost + "（仅表示地址使用 HTTPS，不代表网站可信或已审计证书）" +
                    (certificateEventsAvailable ? "" : "；当前运行时不支持证书错误通知")
                : "不安全 · HTTP · " + uri.IdnHost + "：连接未加密，请勿输入敏感信息。";
        }

        private async Task ConfirmExternalUriAsync(string value, bool userInitiated)
        {
            Uri uri;
            if (isClosed || !Uri.TryCreate(value, UriKind.Absolute, out uri)) return;
            // Only launch a small set of useful external protocols after an explicit gesture.
            // In particular, never launch javascript/data/file, shell or arbitrary app protocols.
            if (!userInitiated || (uri.Scheme != "mailto" && uri.Scheme != "tel"))
            {
                ActionStatus.Text = "已拦截非 HTTP/HTTPS 导航；仅用户触发的 mailto/tel 链接可在确认后交给外部应用。";
                return;
            }
            if (dialogOpen) return;
            dialogOpen = true;
            try
            {
                var result = await new ContentDialog
                {
                    Title = "打开外部应用？",
                    Content = "此操作会将以下地址交给系统关联的应用，可能离开浏览器：\n" + uri.AbsoluteUri,
                    PrimaryButtonText = "打开外部应用",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                }.ShowAsync();
                if (!isClosed && result == ContentDialogResult.Primary && !await Launcher.LaunchUriAsync(uri))
                    ActionStatus.Text = "没有可打开该协议的应用。";
            }
            catch (Exception ex)
            {
                if (!isClosed) ActionStatus.Text = "未打开外部应用：" + ex.Message;
            }
            finally { dialogOpen = false; }
        }

        private async void CoreWebView2_PermissionRequested(CoreWebView2 sender, CoreWebView2PermissionRequestedEventArgs args)
        {
            // This SDK has no SavesInProfile switch. App rules are consulted on every event.
            args.State = CoreWebView2PermissionState.Deny;
            if (isClosed || core != sender || !IsWebUri(args.Uri)) return;
            string origin = new Uri(args.Uri).GetLeftPart(UriPartial.Authority);
            string permission = args.PermissionKind.ToString();
            string state;
            if (App3.Settings.TryGetSitePermissionRule(origin, permission, out state))
            {
                args.State = state == "Allow" ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                return;
            }
            if (dialogOpen) return;
            var deferral = args.GetDeferral();
            int version = documentVersion;
            dialogOpen = true;
            try
            {
                var remember = new CheckBox { Content = "记住此站点的选择", IsChecked = false };
                var content = new StackPanel { Spacing = 8 };
                content.Children.Add(new TextBlock
                {
                    Text = "请求来源：" + origin + "\n权限：" + permission + "\n仅在信任该站点时允许；Windows 系统权限仍然适用。",
                    TextWrapping = TextWrapping.Wrap
                });
                content.Children.Add(remember);
                var result = await new ContentDialog
                {
                    Title = "站点权限请求", Content = content,
                    PrimaryButtonText = "允许", SecondaryButtonText = "拒绝", CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                }.ShowAsync();
                if (isClosed || core != sender || version != documentVersion) return;
                bool allow = result == ContentDialogResult.Primary;
                args.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                if (remember.IsChecked == true && result != ContentDialogResult.None)
                    App3.Settings.SaveSitePermissionRule(origin, permission, allow ? "Allow" : "Deny");
            }
            catch (Exception ex)
            {
                args.State = CoreWebView2PermissionState.Deny;
                if (!isClosed) ActionStatus.Text = "权限请求未获批准：" + ex.Message;
            }
            finally
            {
                dialogOpen = false;
                deferral.Complete();
            }
        }

        private void CoreWebView2_ServerCertificateErrorDetected(CoreWebView2 sender, CoreWebView2ServerCertificateErrorDetectedEventArgs args)
        {
            args.Action = CoreWebView2ServerCertificateErrorAction.Cancel;
            if (isClosed) return;
            certificateError = true;
            UpdateSecurityStatus(sender.Source);
        }

        private void OpenFind_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed) return;
            FindBar.Visibility = Visibility.Visible;
            FindTextBox.Focus(FocusState.Programmatic);
            FindTextBox.SelectAll();
            ActionStatus.Text = "文本查找使用 window.find：不区分大小写、循环查找，不提供总数；跨域框架、PDF、画布和部分动态内容可能无法查找。会改变网页文本选区。";
        }

        private bool findBusy;

        private async Task FindTextAsync(bool backwards)
        {
            if (isClosed || core == null || findBusy) return;
            string text = FindTextBox.Text;
            if (string.IsNullOrWhiteSpace(text)) { ActionStatus.Text = "请输入查找文本。"; return; }
            if (!IsWebUri(core.Source) || WebNavigating)
            {
                ActionStatus.Text = "请等待网页加载完成后查找。";
                return;
            }
            int version = documentVersion;
            findBusy = true;
            try
            {
                // JSON quoting prevents search input from becoming executable script.
                string quoted = Windows.Data.Json.JsonValue.CreateStringValue(text).Stringify();
                string result = await core.ExecuteScriptAsync(
                    "(() => { if (typeof window.find !== 'function') return null; return window.find(" +
                    quoted + ", false, " + (backwards ? "true" : "false") + ", true, false, false, false); })()");
                if (isClosed || version != documentVersion) return;
                ActionStatus.Text = result == "true" ? "已选中匹配文本（循环查找，不统计总数）。" :
                    result == "false" ? "未找到匹配文本；框架、PDF、画布或动态内容可能无法查找。" :
                    "当前页面不支持 window.find；可聚焦网页后尝试运行时原生 Ctrl+F。";
            }
            catch (Exception ex) { if (!isClosed) ActionStatus.Text = "查找失败：" + ex.Message; }
            finally { findBusy = false; }
        }

        private void FindPrevious_Click(object sender, RoutedEventArgs e) => _ = FindTextAsync(true);
        private void FindNext_Click(object sender, RoutedEventArgs e) => _ = FindTextAsync(false);
        private void FindTextBox_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                _ = FindTextAsync((Window.Current.CoreWindow.GetKeyState(VirtualKey.Shift) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0);
            }
            else if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                CloseFind_Click(null, null);
            }
        }

        private void CloseFind_Click(object sender, RoutedEventArgs e)
        {
            FindBar.Visibility = Visibility.Collapsed;
            LinkBox.Focus(FocusState.Programmatic);
        }

        private void AddZoomShortcut(int key, VirtualKeyModifiers modifiers)
        {
            var accelerator = new KeyboardAccelerator { Key = (VirtualKey)key, Modifiers = modifiers };
            accelerator.Invoked += PageShortcut_Invoked;
            KeyboardAccelerators.Add(accelerator);
        }

        private void PageShortcut_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
        {
            if (isClosed || Browser?.SelectedTab?.Content != Frame) return;
            switch (sender.Key)
            {
                case VirtualKey.F: OpenFind_Click(null, null); break;
                case VirtualKey.L:
                    LinkBox.Focus(FocusState.Programmatic);
                    LinkBox.SelectAll();
                    break;
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0: _ = SetZoomAsync(100); break;
                case VirtualKey.Add:
                case (VirtualKey)187: _ = SetZoomAsync(zoomPercent + 10); break;
                case VirtualKey.Subtract:
                case (VirtualKey)189: _ = SetZoomAsync(zoomPercent - 10); break;
                default: return;
            }
            args.Handled = true;
        }

        private async Task SetZoomAsync(int requested)
        {
            if (isClosed || core == null || zoomBusy) return;
            if (!IsWebUri(core.Source) || WebNavigating)
            {
                ActionStatus.Text = "请等待网页加载完成后缩放。";
                return;
            }
            int target = Math.Max(50, Math.Min(200, requested));
            int version = documentVersion;
            zoomBusy = true;
            try
            {
                string scale = (target / 100.0).ToString(CultureInfo.InvariantCulture);
                string result = await core.ExecuteScriptAsync(
                    "(() => { if (!document.body) return false; document.body.style.zoom = '" + scale + "'; return true; })()");
                if (isClosed || version != documentVersion) return;
                if (result != "true")
                {
                    ActionStatus.Text = "页面没有可缩放的正文。";
                    return;
                }
                zoomPercent = target;
                ZoomResetButton.Content = target + "%";
                ActionStatus.Text = "已请求 CSS 缩放 " + target + "%（范围 50%–200%，网站样式或脚本可覆盖）。";
            }
            catch (Exception ex) { if (!isClosed) ActionStatus.Text = "缩放失败：" + ex.Message; }
            finally { zoomBusy = false; }
        }

        private void ZoomOut_Click(object sender, RoutedEventArgs e) => _ = SetZoomAsync(zoomPercent - 10);
        private void ZoomIn_Click(object sender, RoutedEventArgs e) => _ = SetZoomAsync(zoomPercent + 10);
        private void ZoomReset_Click(object sender, RoutedEventArgs e) => _ = SetZoomAsync(100);

        private void CopyLink_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null) return;
            try
            {
                string url = core.Source;
                if (!IsWebUri(url)) { ActionStatus.Text = "当前没有可复制的网页链接。"; return; }
                var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                data.SetText(url);
                Clipboard.SetContent(data);
                ActionStatus.Text = "已复制当前网页链接。二维码生成暂不支持。";
            }
            catch (Exception ex) { ActionStatus.Text = "复制链接失败：" + ex.Message; }
        }

        private async void QrCode_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null || !IsWebUri(core.Source))
            {
                ActionStatus.Text = "当前没有可分享的网页链接。";
                return;
            }
            try
            {
                string url = core.Source;
                var generator = new QRCoder.QRCodeGenerator();
                var data = generator.CreateQrCode(url, QRCoder.QRCodeGenerator.ECCLevel.Q);
                var qr = new QRCoder.PngByteQRCode(data);
                byte[] png = qr.GetGraphic(10);
                using (var stream = new MemoryStream(png))
                {
                    var bitmap = new Windows.UI.Xaml.Media.Imaging.BitmapImage();
                    await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
                    var image = new Image { Source = bitmap, Width = 280, Height = 280, Stretch = Windows.UI.Xaml.Media.Stretch.Uniform };
                    await new ContentDialog { Title = "网页二维码", Content = image, CloseButtonText = "关闭" }.ShowAsync();
                }
            }
            catch (Exception ex) { ActionStatus.Text = "生成二维码失败：" + ex.Message; }
        }

        private async void ReadingMode_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null || dialogOpen) return;
            if (!IsWebUri(core.Source) || WebNavigating)
            {
                ActionStatus.Text = "请等待网页加载完成后提取阅读文本。";
                return;
            }
            int version = documentVersion;
            dialogOpen = true;
            try
            {
                string result = await core.ExecuteScriptAsync(
                    "(() => { const root = document.querySelector('article') || document.querySelector('main') || document.body; " +
                    "const text = root ? root.innerText : ''; return { text: text.slice(0, 200000), truncated: text.length > 200000 }; })()");
                if (isClosed || version != documentVersion) return;
                var extracted = Windows.Data.Json.JsonObject.Parse(result);
                string text = extracted.GetNamedString("text");
                if (string.IsNullOrWhiteSpace(text))
                {
                    ActionStatus.Text = "当前页面没有可提取的阅读文本（PDF、画布和框架内容可能无法提取）。";
                    return;
                }
                var content = new StackPanel { Spacing = 8, MaxWidth = 640 };
                content.Children.Add(new TextBlock
                {
                    Text = "只读文本快照：优先提取 article / main，否则提取页面正文。不修改网页 DOM；不含图片、排版和交互，框架或动态内容可能缺失。" +
                        (extracted.GetNamedBoolean("truncated") ? " 文本超过 200000 字符，已截断。" : ""),
                    TextWrapping = TextWrapping.Wrap
                });
                var reader = new TextBox
                {
                    Text = text, IsReadOnly = true, AcceptsReturn = true,
                    TextWrapping = TextWrapping.Wrap, Height = 400, FontSize = 18,
                    IsSpellCheckEnabled = false
                };
                ScrollViewer.SetVerticalScrollBarVisibility(reader, ScrollBarVisibility.Auto);
                content.Children.Add(reader);
                await new ContentDialog
                {
                    Title = "阅读文本", Content = content,
                    CloseButtonText = "关闭", DefaultButton = ContentDialogButton.Close
                }.ShowAsync();
            }
            catch (Exception ex) { if (!isClosed) ActionStatus.Text = "提取阅读文本失败：" + ex.Message; }
            finally { dialogOpen = false; }
        }

        private void Print_Click(object sender, RoutedEventArgs e) => ShowPrintUi(CoreWebView2PrintDialogKind.Browser);
        private void SystemPrint_Click(object sender, RoutedEventArgs e) => ShowPrintUi(CoreWebView2PrintDialogKind.System);
        private void ShowPrintUi(CoreWebView2PrintDialogKind kind)
        {
            if (isClosed || core == null || !IsWebUri(core.Source) || WebNavigating)
            {
                ActionStatus.Text = "请等待网页加载完成后打印。";
                return;
            }
            try
            {
                core.ShowPrintUI(kind);
                ActionStatus.Text = kind == CoreWebView2PrintDialogKind.Browser
                    ? "已打开 WebView2 打印预览。"
                    : "已打开系统打印机对话框。";
            }
            catch (Exception ex) { ActionStatus.Text = "打开打印界面失败：" + ex.Message; }
        }

        private async Task<StorageFile> CreatePdfAsync()
        {
            var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = "网页" };
            picker.FileTypeChoices.Add("PDF 文档", new List<string> { ".pdf" });
            var file = await picker.PickSaveFileAsync();
            if (file == null || isClosed) return null;
            bool saved = await core.PrintToPdfAsync(file.Path, null);
            return saved ? file : null;
        }

        private async void SavePdf_Click(object sender, RoutedEventArgs e)
        {
            if (isClosed || core == null || printBusy || !IsWebUri(core.Source) || WebNavigating) return;
            printBusy = true;
            int version = documentVersion;
            try
            {
                var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = "网页" };
                picker.FileTypeChoices.Add("PDF 文档", new List<string> { ".pdf" });
                var file = await picker.PickSaveFileAsync();
                if (file == null || isClosed || version != documentVersion) return;
                bool saved = await core.PrintToPdfAsync(file.Path, null);
                if (!isClosed) ActionStatus.Text = saved ? "已保存 PDF。" : "WebView2 未能生成 PDF。";
            }
            catch (Exception ex) { if (!isClosed) ActionStatus.Text = "保存 PDF 失败：" + ex.Message; }
            finally { printBusy = false; }
        }

        private static async Task WriteProcessLogAsync(string kind)
        {
            await logGate.WaitAsync();
            try
            {
                var folder = ApplicationData.Current.LocalFolder;
                var file = await folder.CreateFileAsync("WebView2-process.log", CreationCollisionOption.OpenIfExists);
                if ((await file.GetBasicPropertiesAsync()).Size > 1024 * 1024)
                    file = await folder.CreateFileAsync("WebView2-process.log", CreationCollisionOption.ReplaceExisting);
                // Avoid recording page URLs, query strings or content in the crash log.
                await FileIO.AppendTextAsync(file, DateTimeOffset.UtcNow.ToString("O") + " ProcessFailed: " + kind + Environment.NewLine);
            }
            catch (Exception ex) { Debug.WriteLine("写入 WebView2 故障日志失败: " + ex); }
            finally { logGate.Release(); }
        }

        private async void CoreWebView2_ProcessFailed(CoreWebView2 sender, CoreWebView2ProcessFailedEventArgs args)
        {
            string kind = args.ProcessFailedKind.ToString();
            bool browserExited = args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited;
            string recoveryUrl = "about:blank";
            try { if (IsWebUri(sender.Source)) recoveryUrl = sender.Source; }
            catch (Exception ex) { Debug.WriteLine(ex); }
            await WriteProcessLogAsync(kind);
            if (isClosed) return;
            WebNavigating = false;
            ProgressBar.Visibility = Visibility.Collapsed;
            ActionStatus.Text = "浏览进程异常：" + kind + "。已尝试记录至 LocalFolder/WebView2-process.log。";
            if (dialogOpen) return;
            dialogOpen = true;
            try
            {
                var result = await new ContentDialog
                {
                    Title = "网页进程异常",
                    Content = browserExited ? "浏览器进程已退出，需要在新标签页重新打开。未保存的网页数据可能丢失。" :
                        "是否重新加载网页？未保存的网页数据可能丢失。",
                    PrimaryButtonText = browserExited ? "重新打开标签页" : "重新加载",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close
                }.ShowAsync();
                if (isClosed || result != ContentDialogResult.Primary) return;
                if (browserExited)
                {
                    var browser = Browser;
                    if (browser == null)
                    {
                        ActionStatus.Text = "主窗口不可用，请手动新建标签页并重试。";
                        return;
                    }
                    browser.OpenTab(recoveryUrl);
                    CloseWebView();
                }
                else if (core != null) core.Reload();
            }
            catch (Exception ex) { if (!isClosed) ActionStatus.Text = "恢复失败，请关闭并重新打开此标签页：" + ex.Message; }
            finally { dialogOpen = false; }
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
            EdgeWebView.CoreWebView2Initialized -= EdgeWebView_CoreWebView2Initialized;
            if (core != null)
            {
                core.NewWindowRequested -= CoreWebView2_NewWindowRequested;
                core.NavigationStarting -= CoreWebView2_NavigationStarting;
                core.NavigationCompleted -= CoreWebView2_NavigationCompleted;
                core.SourceChanged -= CoreWebView2_SourceChanged;
                core.DocumentTitleChanged -= CoreWebView2_DocumentTitleChanged;
                core.HistoryChanged -= CoreWebView2_HistoryChanged;
                core.ProcessFailed -= CoreWebView2_ProcessFailed;
                core.PermissionRequested -= CoreWebView2_PermissionRequested;
                if (certificateEventsAvailable)
                    core.ServerCertificateErrorDetected -= CoreWebView2_ServerCertificateErrorDetected;
                core.DownloadStarting -= DownloadManager.Starting;
                if (DownloadManager.DeferClose(core, () =>
                {
                    try { EdgeWebView.Close(); } catch (Exception ex) { Debug.WriteLine(ex); }
                    core = null;
                })) return;
                try { core.Stop(); }
                catch (Exception ex) { Debug.WriteLine("停止 WebView2 失败: " + ex); }
                core = null;
            }
            try { EdgeWebView.Close(); }
            catch (Exception ex) { Debug.WriteLine("关闭 WebView2 失败: " + ex); }
        }

        private async void EdgeWebView_CoreWebView2Initialized(WebView2 sender, CoreWebView2InitializedEventArgs args)
        {
            if (isClosed || isLoaded) return;
            if (args.Exception != null || sender.CoreWebView2 == null)
            {
                CloseWebView();
                await App.ShowErrorAsync("浏览内核初始化失败，请确认已安装 Microsoft Edge WebView2 Runtime。" + args.Exception?.Message);
                return;
            }
            try
            {
                isLoaded = true;
                core = sender.CoreWebView2;
                ((App)Application.Current).RegisterProfile(core.Profile);
                core.PermissionRequested += CoreWebView2_PermissionRequested;
                core.NewWindowRequested += CoreWebView2_NewWindowRequested;
                core.NavigationStarting += CoreWebView2_NavigationStarting;
                core.NavigationCompleted += CoreWebView2_NavigationCompleted;
                core.SourceChanged += CoreWebView2_SourceChanged;
                core.DocumentTitleChanged += CoreWebView2_DocumentTitleChanged;
                core.HistoryChanged += CoreWebView2_HistoryChanged;
                core.ProcessFailed += CoreWebView2_ProcessFailed;
                core.DownloadStarting += DownloadManager.Starting;
                try
                {
                    core.ServerCertificateErrorDetected += CoreWebView2_ServerCertificateErrorDetected;
                    certificateEventsAvailable = true;
                }
                catch (Exception ex) { Debug.WriteLine("运行时不支持证书错误通知，保留内核默认验证: " + ex); }
                Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                Timer.Tick += Timer_Tick;
                Timer.Start();
                UpdateNavigation();
                NavigateInput(initialNavigation);
            }
            catch (Exception ex) { Debug.WriteLine("WebView2 初始化失败: " + ex); CloseWebView(); }
        }

        private async void EdgeWebView_Loaded(object sender, RoutedEventArgs e)
        {
            if (isClosed || isLoaded || initializationStarted) return;
            initializationStarted = true;
            try { await EdgeWebView.EnsureCoreWebView2Async(); }
            catch (Exception ex) { Debug.WriteLine("WebView2 初始化失败: " + ex); }
        }
    }
}
