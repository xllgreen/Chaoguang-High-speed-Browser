using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace App3
{
    public sealed partial class Collection : Page
    {
        public static MainPage Browser
        {
            get { return (Window.Current.Content as Frame)?.Content as MainPage; }
        }

        private bool isEditing;
        private bool isBusy;
        private bool isRebinding;

        public Collection()
        {
            this.InitializeComponent();

            double height = Math.Max(0, Math.Min(720, (Application.Current as App).WebViewHeight - 216));
            Grid.MinHeight = height;
            Grid.MaxHeight = height;
            Grid.Height = height;
            Add_Collection_Flyout.ShouldConstrainToRootBounds = false;
            BindCollection(-1);
            Loaded += Page_Loaded;
        }

        private async void Page_Loaded(object sender, RoutedEventArgs e)
        {
            if (isBusy)
            {
                return;
            }

            SetBusy(true);
            try
            {
                await (Application.Current as App).GetCollectionAsync();
                BindCollection(-1);
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("加载收藏夹失败：" + ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void SetBusy(bool value)
        {
            isBusy = value;
            Edit_Collection.IsEnabled = !value;
            Add_Collection.IsEnabled = !value;
            Up_Button.IsEnabled = !value;
            Down_Button.IsEnabled = !value;
            Delete_Button.IsEnabled = !value;
            Complete_Button.IsEnabled = !value;
            ListView.IsEnabled = !value;
        }

        private void BindCollection(int selectedIndex)
        {
            isRebinding = true;
            try
            {
                ListView.SelectedIndex = -1;
                ListView.ItemsSource = (Application.Current as App).CollectionList;
                ListView.SelectedIndex = selectedIndex;
            }
            finally
            {
                isRebinding = false;
            }
        }

        private async Task SaveChangeAsync(Action<List<Collection_List>> change, int selectedIndex)
        {
            if (isBusy)
            {
                return;
            }

            SetBusy(true);
            try
            {
                var app = Application.Current as App;
                var items = app.CollectionList.Select(item => new Collection_List
                {
                    CollectionTitle = item.CollectionTitle,
                    CollectionUri = item.CollectionUri
                }).ToList();
                change(items);
                await app.SaveCollectionAsync(items);
                BindCollection(selectedIndex);
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("保存收藏夹失败：" + ex.Message);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void Add_Collection_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy)
            {
                return;
            }

            Collection_Title.Text = Browser?.SelectedTab?.Header?.ToString() ?? string.Empty;
            Collection_Uri.Text = (Application.Current as App).WebLink;
            Collection_Uri.IsReadOnly = true;
        }

        private async void Add_Collection_Complete_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy)
            {
                return;
            }

            string title = Collection_Title.Text;
            string link = Collection_Uri.Text;
            if (link == "about:blank")
            {
                Add_Collection_Flyout.Hide();
                return;
            }

            await SaveChangeAsync(items =>
            {
                Uri uri;
                if (string.IsNullOrWhiteSpace(title) || title.IndexOfAny(new[] { '\r', '\n' }) >= 0 ||
                    string.IsNullOrWhiteSpace(link) || link.IndexOfAny(new[] { '\r', '\n' }) >= 0 ||
                    !Uri.TryCreate(link, UriKind.Absolute, out uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                    string.IsNullOrWhiteSpace(uri.Host))
                {
                    throw new ArgumentException("请输入完整标题和有效的 HTTP/HTTPS 地址。");
                }
                if (items.Count >= 10000)
                {
                    throw new InvalidOperationException("收藏数量不能超过 10000 条。");
                }
                items.Add(new Collection_List { CollectionTitle = title, CollectionUri = link });
            }, -1);
            Add_Collection_Flyout.Hide();
        }

        private void Edit_Collection_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy)
            {
                return;
            }
            isEditing = true;
            ListView.SelectedIndex = -1;
            DefaultToolBar.Visibility = Visibility.Collapsed;
            EditToolBar.Visibility = Visibility.Visible;
        }

        private async void ListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (isEditing || isBusy || isRebinding || e.AddedItems.Count == 0)
            {
                return;
            }

            var item = ListView.SelectedItem as Collection_List;
            if (item == null)
            {
                return;
            }
            try
            {
                Uri uri;
                if (!Uri.TryCreate(item.CollectionUri, UriKind.Absolute, out uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    throw new ArgumentException("收藏地址无效，仅支持 HTTP/HTTPS 地址。");
                }
                MainPage.Browser.OpenTab(uri.AbsoluteUri);
            }
            catch (Exception ex)
            {
                await App.ShowErrorAsync("打开收藏失败：" + ex.Message);
            }
            finally
            {
                ListView.SelectedIndex = -1;
            }
        }

        private async void Delete_Button_Click(object sender, RoutedEventArgs e)
        {
            int index = ListView.SelectedIndex;
            if (!isBusy && index >= 0 && index < (Application.Current as App).CollectionList.Count)
            {
                await SaveChangeAsync(items => items.RemoveAt(index), -1);
            }
        }

        private void Complete_Button_Click(object sender, RoutedEventArgs e)
        {
            if (isBusy)
            {
                return;
            }
            ListView.SelectedIndex = -1;
            isEditing = false;
            DefaultToolBar.Visibility = Visibility.Visible;
            EditToolBar.Visibility = Visibility.Collapsed;
        }

        private async void Up_Button_Click(object sender, RoutedEventArgs e)
        {
            int index = ListView.SelectedIndex;
            if (!isBusy && index > 0 && index < (Application.Current as App).CollectionList.Count)
            {
                await SaveChangeAsync(items =>
                {
                    var item = items[index];
                    items.RemoveAt(index);
                    items.Insert(index - 1, item);
                }, index - 1);
            }
        }

        private async void Down_Button_Click(object sender, RoutedEventArgs e)
        {
            int index = ListView.SelectedIndex;
            if (!isBusy && index >= 0 && index < (Application.Current as App).CollectionList.Count - 1)
            {
                await SaveChangeAsync(items =>
                {
                    var item = items[index];
                    items.RemoveAt(index);
                    items.Insert(index + 1, item);
                }, index + 1);
            }
        }
    }
}
