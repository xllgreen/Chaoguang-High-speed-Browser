using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Pickers;
using System.Runtime.InteropServices.WindowsRuntime;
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
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;
using Windows.Storage.Provider;
using Windows.ApplicationModel.Core;
using Windows.UI.Core;
using Windows.UI.Xaml.Media.Animation;
using System.Text.RegularExpressions;
using System.Text;
using System.Globalization;
using Windows.Data.Json;

// https://go.microsoft.com/fwlink/?LinkId=234238 上介绍了“空白页”项模板

namespace App3
{
    public sealed partial class Settings : Page
    {
        int SearchTool = 0;
        private const int MaxCollectionCount = 10000;
        private const ulong MaxCollectionFileSize = 10 * 1024 * 1024;
        private bool collectionTransferBusy;
        private bool historyBusy;
        private bool isInitializing = true;
        private bool privacyBusy;
        private const string SitePermissionsKey = "SitePermissions";

        public sealed class SitePermissionRule
        {
            public string Origin { get; set; }
            public string Permission { get; set; }
            public string State { get; set; }
            public string Description { get { return Permission + " · " + (State == "Allow" ? "允许" : "拒绝"); } }
        }

        private static string NormalizePermissionOrigin(string origin)
        {
            Uri uri;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrWhiteSpace(uri.Host))
            {
                throw new ArgumentException("站点权限只支持有效的 HTTP/HTTPS 来源。");
            }
            return uri.GetLeftPart(UriPartial.Authority);
        }

        // Shared application rule store. The browser permission handler must consult this
        // store for every request; deleting a rule does not revoke an existing grant.
        public static IReadOnlyList<SitePermissionRule> GetSitePermissionRules()
        {
            object stored;
            if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(SitePermissionsKey, out stored))
            {
                return new List<SitePermissionRule>();
            }
            var composite = stored as ApplicationDataCompositeValue;
            object raw;
            JsonArray array;
            if (composite == null || !composite.TryGetValue("Rules", out raw) ||
                !(raw is string) || !JsonArray.TryParse((string)raw, out array))
            {
                throw new FormatException("已保存的站点权限数据无法读取，可清空应用权限规则后重试。");
            }
            var rules = new List<SitePermissionRule>();
            foreach (var value in array)
            {
                var item = value.GetObject();
                string origin = NormalizePermissionOrigin(item.GetNamedString("Origin"));
                string permission = item.GetNamedString("Permission");
                string state = item.GetNamedString("State");
                if (string.IsNullOrWhiteSpace(permission) || (state != "Allow" && state != "Deny"))
                {
                    throw new FormatException("已保存的站点权限规则无效。");
                }
                rules.RemoveAll(rule => rule.Origin == origin && rule.Permission == permission);
                rules.Add(new SitePermissionRule { Origin = origin, Permission = permission, State = state });
            }
            return rules.OrderBy(rule => rule.Origin).ThenBy(rule => rule.Permission).ToList();
        }

        public static bool TryGetSitePermissionRule(string origin, string permission, out string state)
        {
            state = null;
            try
            {
                string normalized = NormalizePermissionOrigin(origin);
                var rule = GetSitePermissionRules().FirstOrDefault(item => item.Origin == normalized && item.Permission == permission);
                if (rule == null) return false;
                state = rule.State;
                return true;
            }
            catch (Exception)
            {
                // Missing or damaged rules must never silently authorize a request.
                return false;
            }
        }

        public static void SaveSitePermissionRule(string origin, string permission, string state)
        {
            string normalized = NormalizePermissionOrigin(origin);
            if (string.IsNullOrWhiteSpace(permission) || (state != "Allow" && state != "Deny"))
            {
                throw new ArgumentException("权限名称不能为空，状态必须为 Allow 或 Deny。");
            }
            var rules = GetSitePermissionRules().ToList();
            rules.RemoveAll(rule => rule.Origin == normalized && rule.Permission == permission);
            rules.Add(new SitePermissionRule { Origin = normalized, Permission = permission, State = state });
            WriteSitePermissionRules(rules);
        }

        private static void WriteSitePermissionRules(IEnumerable<SitePermissionRule> rules)
        {
            var array = new JsonArray();
            foreach (var rule in rules)
            {
                var item = new JsonObject();
                item["Origin"] = JsonValue.CreateStringValue(rule.Origin);
                item["Permission"] = JsonValue.CreateStringValue(rule.Permission);
                item["State"] = JsonValue.CreateStringValue(rule.State);
                array.Add(item);
            }
            string json = array.Stringify();
            // A LocalSettings composite is limited to 64 KiB. Leave room for keys
            // and serialization overhead rather than promising unbounded storage.
            if (Encoding.Unicode.GetByteCount(json) > 48 * 1024)
            {
                throw new InvalidOperationException("已保存的站点权限规则过多，请先删除不再使用的规则。");
            }
            var composite = new ApplicationDataCompositeValue();
            composite["Rules"] = json;
            ApplicationData.Current.LocalSettings.Values[SitePermissionsKey] = composite;
        }

        private void RefreshSitePermissions()
        {
            try
            {
                var rules = GetSitePermissionRules();
                SitePermissionsList.ItemsSource = rules;
                SitePermissionsStatusText.Text = rules.Count == 0 ? "尚无已保存的应用权限规则。" : "已保存 " + rules.Count + " 条规则。";
            }
            catch (Exception ex)
            {
                SitePermissionsList.ItemsSource = null;
                SitePermissionsStatusText.Text = "读取站点权限失败：" + ex.Message;
            }
        }

        private void RefreshSitePermissions_Click(object sender, RoutedEventArgs e)
        {
            RefreshSitePermissions();
        }

        private void DeleteSitePermission_Click(object sender, RoutedEventArgs e)
        {
            var rule = (sender as Button)?.Tag as SitePermissionRule;
            if (rule == null) return;
            try
            {
                var rules = GetSitePermissionRules().ToList();
                rules.RemoveAll(item => item.Origin == rule.Origin && item.Permission == rule.Permission);
                WriteSitePermissionRules(rules);
                RefreshSitePermissions();
            }
            catch (Exception ex)
            {
                SitePermissionsStatusText.Text = "删除规则失败：" + ex.Message;
            }
        }

        private void ClearSitePermissions_Click(object sender, RoutedEventArgs e)
        {
            SitePermissionsClearFlyout.Hide();
            try
            {
                ApplicationData.Current.LocalSettings.Values.Remove(SitePermissionsKey);
                RefreshSitePermissions();
            }
            catch (Exception ex)
            {
                SitePermissionsStatusText.Text = "清空规则失败：" + ex.Message;
            }
        }

        private async void InstallExtension_Click(object sender, RoutedEventArgs e)
        {
            StorageFolder extract = null;
            try
            {
                var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
                picker.FileTypeFilter.Add(".crx");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                ExtensionStatusText.Text = "正在检查 CRX 并导入…";
                using (var stream = await file.OpenStreamForReadAsync())
                using (var reader = new BinaryReader(stream))
                {
                    byte[] magic = reader.ReadBytes(4);
                    if (magic.Length != 4 || magic[0] != 0x43 || magic[1] != 0x72 || magic[2] != 0x32 || magic[3] != 0x34)
                        throw new InvalidDataException("仅支持 CRX3 格式。旧版 CRX2 暂不支持。");
                    uint headerLength = reader.ReadUInt32();
                    if (headerLength == 0 || headerLength > 1024 * 1024 || headerLength > stream.Length - stream.Position)
                        throw new InvalidDataException("CRX 头长度无效。");
                    stream.Seek(headerLength, SeekOrigin.Current);
                    var packageFolder = await ApplicationData.Current.LocalFolder.CreateFolderAsync("Extensions", CreationCollisionOption.OpenIfExists);
                    string safeName = Path.GetFileNameWithoutExtension(file.Name);
                    safeName = Regex.Replace(safeName, "[^a-zA-Z0-9_-]", "_");
                    string folderName = safeName + "_" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
                    extract = await packageFolder.CreateFolderAsync(folderName, CreationCollisionOption.GenerateUniqueName);
                    using (var zip = new ZipArchive(stream, ZipArchiveMode.Read, true))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(part => part == ".."))
                                throw new InvalidDataException("扩展压缩包包含无效路径。");
                            var target = Path.GetFullPath(Path.Combine(extract.Path, relative));
                            if (!target.StartsWith(extract.Path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("扩展文件路径越界。");
                            if (string.IsNullOrEmpty(Path.GetFileName(target))) { Directory.CreateDirectory(target); continue; }
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            using (var input = entry.Open()) using (var output = File.Create(target)) input.CopyTo(output);
                        }
                    }
                    var manifest = await extract.TryGetItemAsync("manifest.json") as StorageFile;
                    if (manifest == null) throw new InvalidDataException("CRX 内未找到根目录 manifest.json。");
                    string json = await FileIO.ReadTextAsync(manifest);
                    var obj = JsonObject.Parse(json);
                    string name = obj.GetNamedString("name", "未命名扩展");
                    string permissions = "未声明传统 permissions";
                    var declared = obj.GetNamedArray("permissions", new JsonArray());
                    if (declared.Count > 0) permissions = string.Join("、", declared.Select(v => v.GetString()));
                    var confirm = await new ContentDialog
                    {
                        Title = "确认安装扩展：" + name,
                        Content = "扩展请求的权限：" + permissions + "。扩展代码将在浏览器中运行；仅安装来自可信来源的文件。",
                        PrimaryButtonText = "安装", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close
                    }.ShowAsync();
                    if (confirm != ContentDialogResult.Primary) { await extract.DeleteAsync(); return; }
                    var browser = Browser;
                    if (browser == null) throw new InvalidOperationException("浏览器窗口不可用。");
                    await browser.InstallBrowserExtensionAsync(extract.Path);
                    ExtensionStatusText.Text = "已导入扩展文件：" + name + "。当前 UWP profile 若未启用扩展支持，WebView2 会拒绝安装；商店页面只能浏览，不能直接安装。";
                }
            }
            catch (Exception ex)
            {
                try { if (extract != null) await extract.DeleteAsync(); } catch (Exception cleanupError) { Debug.WriteLine(cleanupError); }
                ExtensionStatusText.Text = "扩展导入失败：" + ex.Message;
            }
        }

        private void SetPrivacyBusy(bool value)
        {
            privacyBusy = value;
            ClearBrowsingDataButton.IsEnabled = !value;
            ConfirmClearBrowsingDataButton.IsEnabled = !value;
            OpenPrivacyTabButton.IsEnabled = !value;
            ConfirmOpenPrivacyTabButton.IsEnabled = !value;
        }

        private async void ClearBrowsingData_Click(object sender, RoutedEventArgs e)
        {
            if (privacyBusy) return;
            BrowsingDataClearFlyout.Hide();
            SetPrivacyBusy(true);
            PrivacyStatusText.Text = "正在清除 WebView2 浏览数据…";
            try
            {
                var browser = Browser;
                if (browser == null) throw new InvalidOperationException("浏览器窗口不可用。");
                await browser.ClearBrowsingDataAsync();
                PrivacyStatusText.Text = "WebView2 浏览数据已清除。其他打开的标签仍可能重新产生数据。";
            }
            catch (Exception ex)
            {
                PrivacyStatusText.Text = "清除浏览数据失败：" + ex.Message;
            }
            finally
            {
                SetPrivacyBusy(false);
            }
        }

        private async void OpenPrivacyTab_Click(object sender, RoutedEventArgs e)
        {
            if (privacyBusy) return;
            PrivacyTabFlyout.Hide();
            SetPrivacyBusy(true);
            PrivacyStatusText.Text = "正在清除数据并准备隐私标签…";
            try
            {
                var browser = Browser;
                if (browser == null) throw new InvalidOperationException("浏览器窗口不可用。");
                // MainPage owns the active WebView and the new tab's history policy.
                await browser.OpenPrivacyTabAsync();
                PrivacyStatusText.Text = "已打开有限隐私标签；共享 profile 与磁盘数据的生命周期限制仍然存在。";
                browser.SettingsBack_Click(sender, e);
            }
            catch (Exception ex)
            {
                PrivacyStatusText.Text = "打开隐私标签失败：" + ex.Message + " 已完成的数据清理无法撤销。";
            }
            finally
            {
                SetPrivacyBusy(false);
            }
        }

        public static MainPage Browser
        {
            get { return (Window.Current.Content as Frame)?.Content as MainPage; }
        }

        public Settings()
        {
            this.InitializeComponent();

            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue History_Items = (ApplicationDataCompositeValue)LocalSettings.Values["HistoryItems"];
            if (History_Items != null)
            {
                HistoryItems_Selection.SelectedIndex = (int)History_Items["HistoryItems"];
            }
            else
            {
                HistoryItems_Selection.SelectedIndex = 0;
            }

            Theme_Selection.SelectedIndex = (Application.Current as App).ThemeSelected;

            Windows.Storage.ApplicationDataCompositeValue WebView_Mode = (ApplicationDataCompositeValue)LocalSettings.Values["WebView_Mode"];
            if (WebView_Mode != null)
            {
                WebView_Selection.SelectedIndex = (int)WebView_Mode["WebView_Mode"];
            }
            else
            {
                WebView_Selection.SelectedIndex = 0;
            }

            ShowCollection_Switch.IsOn = (Application.Current as App).ShowCollection;
            ShowHistory_Switch.IsOn = (Application.Current as App).ShowHistory;
            ShowDownload_Switch.IsOn = (Application.Current as App).ShowDownload;
            ShowFullScreen_Switch.IsOn = (Application.Current as App).ShowFullScreen;
            Restart_Button.Visibility = Visibility.Collapsed;

            if (!ShowCollection_Switch.IsOn)
            {
                CollectionPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                CollectionPanel.Visibility = Visibility.Visible;
            }
            if (!ShowHistory_Switch.IsOn)
            {
                HistoryPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                HistoryPanel.Visibility = Visibility.Visible;
            }
            if (!ShowDownload_Switch.IsOn)
            {
                DownloadPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                DownloadPanel.Visibility = Visibility.Visible;
            }

            if ((Application.Current as App).SearchToolLink == "https://cn.bing.com/search?q=")
            {
                Search_Selection.SelectedIndex = 0;
                SetSearch_Button.Visibility = Visibility.Collapsed;
            }
            else if ((Application.Current as App).SearchToolLink == "https://www.baidu.com/s?wd=")
            {
                Search_Selection.SelectedIndex = 1;
                SetSearch_Button.Visibility = Visibility.Collapsed;
            }
            else if ((Application.Current as App).SearchToolLink == "https://www.google.com/search?q=")
            {
                Search_Selection.SelectedIndex = 2;
                SetSearch_Button.Visibility = Visibility.Collapsed;
            }
            else if ((Application.Current as App).SearchToolLink == "https://www.sogou.com/web?query=")
            {
                Search_Selection.SelectedIndex = 3;
                SetSearch_Button.Visibility = Visibility.Collapsed;
            }
            else if ((Application.Current as App).SearchToolLink == "https://www.so.com/s?q=")
            {
                Search_Selection.SelectedIndex = 4;
                SetSearch_Button.Visibility = Visibility.Collapsed;
            }
            else
            {
                Search_Selection.SelectedIndex = 5;
                SetSearch_Button.Visibility = Visibility.Visible;
            }
            isInitializing = false;
        }

        private void Theme_SelectionChanged(object sender, RoutedEventArgs e)
        {
            int ThemeSelected = Theme_Selection.SelectedIndex;
            if (ThemeSelected == 0)
            {
                (Window.Current.Content as Frame).RequestedTheme = ElementTheme.Default;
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
                (Window.Current.Content as Frame).RequestedTheme = ElementTheme.Light;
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
                (Window.Current.Content as Frame).RequestedTheme = ElementTheme.Dark;
                ApplicationViewTitleBar TitleBar = ApplicationView.GetForCurrentView().TitleBar;
                TitleBar.ButtonForegroundColor = Colors.White;
                TitleBar.ButtonHoverForegroundColor = Colors.White;
                TitleBar.ButtonPressedForegroundColor = Colors.White;
                TitleBar.ButtonInactiveForegroundColor = Colors.DarkGray;
                TitleBar.ButtonHoverBackgroundColor = Colors.Black;
                TitleBar.ButtonPressedBackgroundColor = Colors.Gray;
            }
            (Application.Current as App).ThemeSelected = ThemeSelected;

            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue App_Theme = new Windows.Storage.ApplicationDataCompositeValue();
            App_Theme["App_Theme"] = Theme_Selection.SelectedIndex;
            LocalSettings.Values["App_Theme"] = App_Theme;
        }

        private void WebView_SelectionChanged(object sender, RoutedEventArgs e)
        {
            int WebViewSelected = WebView_Selection.SelectedIndex;
            //(Application.Current as App).WebViewSelected = WebViewSelected;

            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue WebView_Mode = new Windows.Storage.ApplicationDataCompositeValue();
            WebView_Mode["WebView_Mode"] = WebView_Selection.SelectedIndex;
            LocalSettings.Values["WebView_Mode"] = WebView_Mode;

            Restart_Button.Visibility = Visibility.Visible;
        }

        private void SetCollectionTransferBusy(bool value)
        {
            collectionTransferBusy = value;
            Collection_Import_Button.IsEnabled = !value;
            Collection_Export_Button.IsEnabled = !value;
        }

        private static List<Collection_List> ParseCollectionText(string text)
        {
            using (var reader = new StringReader(text))
            {
                int count;
                if (!int.TryParse(reader.ReadLine(), NumberStyles.None, CultureInfo.InvariantCulture, out count) ||
                    count < 0 || count > MaxCollectionCount)
                {
                    throw new FormatException("收藏数量必须是 0 到 10000 之间的整数。");
                }

                var items = new List<Collection_List>(count);
                for (int i = 0; i < count; i++)
                {
                    string title = reader.ReadLine();
                    string link = reader.ReadLine();
                    Uri uri;
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(link) ||
                        !string.Equals(link, link.Trim(), StringComparison.Ordinal) ||
                        !Uri.TryCreate(link, UriKind.Absolute, out uri) ||
                        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                        string.IsNullOrWhiteSpace(uri.Host))
                    {
                        throw new FormatException("第 " + (i + 1) + " 条收藏缺少完整标题或有效的 HTTP/HTTPS 地址。");
                    }
                    items.Add(new Collection_List { CollectionTitle = title, CollectionUri = link });
                }

                string extra;
                while ((extra = reader.ReadLine()) != null)
                {
                    if (!string.IsNullOrWhiteSpace(extra))
                    {
                        throw new FormatException("收藏文件包含超出声明数量的内容。");
                    }
                }
                return items;
            }
        }

        private async void Collection_Import(object sender, RoutedEventArgs e)
        {
            if (collectionTransferBusy)
            {
                return;
            }
            SetCollectionTransferBusy(true);
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
                picker.FileTypeFilter.Add(".txt");
                var file = await picker.PickSingleFileAsync();
                if (file == null)
                {
                    return;
                }
                var properties = await file.GetBasicPropertiesAsync();
                if (properties.Size > MaxCollectionFileSize)
                {
                    throw new FormatException("收藏文件不能超过 10 MiB。");
                }

                string text;
                using (var stream = await file.OpenStreamForReadAsync())
                {
                    if (stream.Length > (long)MaxCollectionFileSize)
                    {
                        throw new FormatException("收藏文件不能超过 10 MiB。");
                    }
                    using (var reader = new StreamReader(stream))
                    {
                        // Bound the read even if the selected file grows after the size check.
                        var buffer = new char[4096];
                        var content = new StringBuilder();
                        int read;
                        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            if ((long)content.Length + read > (long)MaxCollectionFileSize ||
                                stream.Length > (long)MaxCollectionFileSize)
                            {
                                throw new FormatException("收藏文件不能超过 10 MiB。");
                            }
                            content.Append(buffer, 0, read);
                        }
                        text = content.ToString();
                    }
                }
                var items = ParseCollectionText(text);
                await (Application.Current as App).SaveCollectionAsync(items);
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("导入收藏失败：" + ex.Message);
            }
            finally
            {
                SetCollectionTransferBusy(false);
            }
        }

        private async void Collection_Export(object sender, RoutedEventArgs e)
        {
            if (collectionTransferBusy)
            {
                return;
            }
            SetCollectionTransferBusy(true);
            try
            {
                var snapshot = (Application.Current as App).CollectionList.Select(item => new Collection_List
                {
                    CollectionTitle = item.CollectionTitle,
                    CollectionUri = item.CollectionUri
                }).ToList();
                var content = new StringBuilder();
                content.Append(snapshot.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
                foreach (var item in snapshot)
                {
                    if (item.CollectionTitle == null || item.CollectionUri == null ||
                        item.CollectionTitle.IndexOfAny(new[] { '\r', '\n' }) >= 0 ||
                        item.CollectionUri.IndexOfAny(new[] { '\r', '\n' }) >= 0)
                    {
                        throw new FormatException("收藏标题和地址必须是完整的单行文本。");
                    }
                    content.Append(item.CollectionTitle).Append('\n').Append(item.CollectionUri).Append('\n');
                }
                string text = content.ToString();
                ParseCollectionText(text);
                if ((ulong)Encoding.UTF8.GetByteCount(text) + 3 > MaxCollectionFileSize)
                {
                    throw new FormatException("导出的收藏文件不能超过 10 MiB。");
                }

                var picker = new Windows.Storage.Pickers.FileSavePicker();
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
                picker.FileTypeChoices.Add("文本文档", new List<string> { ".txt" });
                picker.DefaultFileExtension = ".txt";
                picker.SuggestedFileName = "EdgeCollections";
                var file = await picker.PickSaveFileAsync();
                if (file == null)
                {
                    return;
                }
                await FileIO.WriteTextAsync(file, text);
                var status = await CachedFileManager.CompleteUpdatesAsync(file);
                if (status != FileUpdateStatus.Complete && status != FileUpdateStatus.CompleteAndRenamed)
                {
                    throw new IOException("文件更新未完成，请检查保存位置后重试。");
                }
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("导出收藏失败：" + ex.Message);
            }
            finally
            {
                SetCollectionTransferBusy(false);
            }
        }

        private async void History_Clear(object sender, RoutedEventArgs e)
        {
            if (historyBusy)
            {
                return;
            }
            historyBusy = true;
            History_Clear_Button.IsEnabled = false;
            HistoryItems_Selection.IsEnabled = false;
            try
            {
                HistoryClearFlyout.Hide();
                await (Application.Current as App).ClearHistoryAsync();
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("清空历史记录失败：" + ex.Message);
            }
            finally
            {
                historyBusy = false;
                History_Clear_Button.IsEnabled = true;
                HistoryItems_Selection.IsEnabled = true;
            }
        }

        private void Collection_Toggled(object sender, RoutedEventArgs e)
        {
            (Application.Current as App).ShowCollection = ShowCollection_Switch.IsOn;
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue ShowCollectionSwitch = new Windows.Storage.ApplicationDataCompositeValue();
            ShowCollectionSwitch["ShowCollectionSwitch"] = ShowCollection_Switch.IsOn;
            LocalSettings.Values["ShowCollectionSwitch"] = ShowCollectionSwitch;

            if(!ShowCollection_Switch.IsOn)
            {
                CollectionPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                CollectionPanel.Visibility = Visibility.Visible;
            }
        }
        private void History_Toggled(object sender, RoutedEventArgs e)
        {
            (Application.Current as App).ShowHistory = ShowHistory_Switch.IsOn;
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue ShowHistorySwitch = new Windows.Storage.ApplicationDataCompositeValue();
            ShowHistorySwitch["ShowHistorySwitch"] = ShowHistory_Switch.IsOn;
            LocalSettings.Values["ShowHistorySwitch"] = ShowHistorySwitch;

            if (!ShowHistory_Switch.IsOn)
            {
                HistoryPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                HistoryPanel.Visibility = Visibility.Visible;
            }
        }
        private void Download_Toggled(object sender, RoutedEventArgs e)
        {
            (Application.Current as App).ShowDownload = ShowDownload_Switch.IsOn;
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue ShowDownloadSwitch = new Windows.Storage.ApplicationDataCompositeValue();
            ShowDownloadSwitch["ShowDownloadSwitch"] = ShowDownload_Switch.IsOn;
            LocalSettings.Values["ShowDownloadSwitch"] = ShowDownloadSwitch;

            if (!ShowDownload_Switch.IsOn)
            {
                DownloadPanel.Visibility = Visibility.Collapsed;
            }
            else
            {
                DownloadPanel.Visibility = Visibility.Visible;
            }
        }

        private void FullScreen_Toggled(object sender, RoutedEventArgs e)
        {
            (Application.Current as App).ShowFullScreen = ShowFullScreen_Switch.IsOn;
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue ShowFullScreenSwitch = new Windows.Storage.ApplicationDataCompositeValue();
            ShowFullScreenSwitch["ShowFullScreenSwitch"] = ShowFullScreen_Switch.IsOn;
            LocalSettings.Values["ShowFullScreenSwitch"] = ShowFullScreenSwitch;
        }

        private async void HistoryItems_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isInitializing || historyBusy || HistoryItems_Selection.SelectedIndex < 0)
            {
                return;
            }
            historyBusy = true;
            History_Clear_Button.IsEnabled = false;
            HistoryItems_Selection.IsEnabled = false;
            try
            {
                ApplicationDataContainer localSettings = ApplicationData.Current.LocalSettings;
                var historyItems = new ApplicationDataCompositeValue();
                historyItems["HistoryItems"] = HistoryItems_Selection.SelectedIndex;
                localSettings.Values["HistoryItems"] = historyItems;
                await (Application.Current as App).GetHistoryAsync();
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("更新历史记录条数失败：" + ex.Message);
            }
            finally
            {
                historyBusy = false;
                History_Clear_Button.IsEnabled = true;
                HistoryItems_Selection.IsEnabled = true;
            }
        }

        private async void Restart(object sender, RoutedEventArgs e)
        {
            try
            {
                await CoreApplication.RequestRestartAsync(string.Empty);
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("重启失败：" + ex.Message);
            }
        }

        private void Search_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            SearchTool = Search_Selection.SelectedIndex;
            if (Search_Selection.SelectedIndex == 5)
            {
                SetSearch_Button.Visibility = Visibility.Visible;
            }
            else
            {
                SetSearch_Button.Visibility = Visibility.Collapsed;
            }

            if(Search_Selection.SelectedIndex == 0)
            {
                (Application.Current as App).SearchToolLink = "https://cn.bing.com/search?q=";
            }
            else if (Search_Selection.SelectedIndex == 1)
            {
                (Application.Current as App).SearchToolLink = "https://www.baidu.com/s?wd=";
            }
            else if (Search_Selection.SelectedIndex == 2)
            {
                (Application.Current as App).SearchToolLink = "https://www.google.com/search?q=";
            }
            else if (Search_Selection.SelectedIndex == 3)
            {
                (Application.Current as App).SearchToolLink = "https://www.sogou.com/web?query=";
            }
            else if (Search_Selection.SelectedIndex == 4)
            {
                (Application.Current as App).SearchToolLink = "https://www.so.com/s?q=";
            }
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue SearchLink = new Windows.Storage.ApplicationDataCompositeValue();
            SearchLink["SearchLink"] = (Application.Current as App).SearchToolLink;
            LocalSettings.Values["SearchLink"] = SearchLink;
        }

        private void SetSearch_Click(object sender, RoutedEventArgs e)
        {
            Search_Link.Text = (Application.Current as App).SearchToolLink;
        }

        private void SetSearch_Complete(object sender, RoutedEventArgs e)
        {
            string Link = Search_Link.Text;

            MatchCollection IsMatch = Regex.Matches(Link, @"^(https?)://");

            int CanWebNav = 0;
            foreach (Match m in IsMatch)
            {
                CanWebNav++;
            }

            if (CanWebNav > 0)
            {
                Set_SearchLink_Flyout.Hide();
                (Application.Current as App).SearchToolLink = Link;
            }
            else
            {
                IsMatch = Regex.Matches(Link, @"\.");
                foreach (Match m in IsMatch)
                {
                    CanWebNav++;
                }
                if (CanWebNav > 0)
                {
                    Link = "https://" + Search_Link.Text;

                    Set_SearchLink_Flyout.Hide();
                    (Application.Current as App).SearchToolLink = Link;
                }
                else
                {

                }
            }
            ApplicationDataContainer LocalSettings = Windows.Storage.ApplicationData.Current.LocalSettings;
            Windows.Storage.ApplicationDataCompositeValue SearchLink = new Windows.Storage.ApplicationDataCompositeValue();
            SearchLink["SearchLink"] = (Application.Current as App).SearchToolLink;
            LocalSettings.Values["SearchLink"] = SearchLink;
        }

        private void Frame_Loaded(object sender, RoutedEventArgs e)
        {
            Window.Current.SetTitleBar(AppTitleBar);
            EntranceAnimation.Begin();
            RefreshSitePermissions();
        }

        private void ProjectHome_Click(object sender, RoutedEventArgs e)
        {
            Browser.SettingsBack_Click(sender, e);
            MainPage.Browser.OpenTab("https://github.com/MSEDGE-CORE/Edge18");
        }

        private void CheckForUpdate_Click(object sender, RoutedEventArgs e)
        {
            Browser.SettingsBack_Click(sender, e);
            MainPage.Browser.OpenTab("https://github.com/MSEDGE-CORE/Edge18/releases");
        }

        private void SendFeedback_Click(object sender, RoutedEventArgs e)
        {
            Browser.SettingsBack_Click(sender, e);
            MainPage.Browser.OpenTab("https://github.com/MSEDGE-CORE/Edge18/issues");
        }
    }
}
