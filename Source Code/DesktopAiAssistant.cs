using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Edge18.Desktop;

// AI 侧边助手：自带 OpenAI 兼容接口地址/密钥/模型；可在首次向导或设置中配置，可关闭；
// 未填写接口地址或密钥时 AiIsConfigured=false，侧边栏只提示配置，绝不发起任何网络请求。
public sealed partial class MainWindow
{
    private static readonly HttpClient AiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

    private Grid aiLayer;
    private StackPanel aiChatPanel;
    private TextBox aiInput;
    private readonly List<(string role, string content)> aiHistory = new();

    private bool AiIsConfigured =>
        preferences.AiEnabled &&
        !string.IsNullOrWhiteSpace(preferences.AiEndpoint) &&
        !string.IsNullOrWhiteSpace(preferences.AiApiKey);

    // 设置 → “AI 侧边助手（可选）”分区；对话框关闭时统一保存。
    private void BuildAiSettings(StackPanel panel, ContentDialog owner)
    {
        panel.Children.Add(new TextBlock
        {
            Text = "AI 侧边助手（可选）",
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 10, 0, 0)
        });

        var enable = new ToggleSwitch { Header = "启用 AI 侧边助手", IsOn = preferences.AiEnabled };
        var endpoint = new TextBox
        {
            Header = "接口地址（OpenAI 兼容，如 https://api.openai.com/v1 或 https://api.deepseek.com/v1）",
            Text = preferences.AiEndpoint ?? ""
        };
        var key = new PasswordBox { Header = "API 密钥", Password = preferences.AiApiKey ?? "" };
        var model = new TextBox { Header = "模型名称", Text = string.IsNullOrWhiteSpace(preferences.AiModel) ? "gpt-4o-mini" : preferences.AiModel };
        var hint = new TextBlock
        {
            Text = "仅当“启用”且接口地址与密钥均填写时才会发起请求；请求由你配置的服务发出，浏览器不内置密钥，密钥仅保存在本机 preferences.json。全部留空或关闭开关时，助手不会联网。也可在首次使用向导中设置。",
            Opacity = 0.7,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        };

        panel.Children.Add(enable);
        panel.Children.Add(endpoint);
        panel.Children.Add(key);
        panel.Children.Add(model);
        panel.Children.Add(hint);

        if (owner != null)
        {
            owner.Closed += async (_, _) =>
            {
                try
                {
                    preferences.AiEnabled = enable.IsOn;
                    preferences.AiEndpoint = endpoint.Text?.Trim() ?? "";
                    preferences.AiApiKey = key.Password ?? "";
                    preferences.AiModel = string.IsNullOrWhiteSpace(model.Text) ? "gpt-4o-mini" : model.Text.Trim();
                    await SavePreferencesAsync();
                }
                catch { }
            };
        }
    }

    private void ShowAiSidebar()
    {
        try
        {
            if (aiLayer == null) EnsureAiLayer();
            bool show = aiLayer.Visibility != Visibility.Visible;
            aiLayer.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show && aiChatPanel.Children.Count == 0)
            {
                if (AiIsConfigured)
                    AddAiMessage("assistant", "你好，我是 AI 侧边助手。可以让我总结当前网页、翻译、解释选中内容或回答问题。");
                else
                    AddAiMessage("system", "AI 助手尚未配置或已关闭。请在“设置 → AI 侧边助手”填写接口地址与 API 密钥（也可在首次使用向导中设置）。未填写地址或密钥时不会发起任何请求。");
            }
            if (show) aiInput?.Focus(FocusState.Programmatic);
        }
        catch (Exception ex) { Status.Text = "打开 AI 助手失败：" + ex.Message; }
    }

    private void EnsureAiLayer()
    {
        aiChatPanel = new StackPanel { Spacing = 8, Padding = new Thickness(12) };
        var scroll = new ScrollViewer { Content = aiChatPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1);

        var header = new Grid { Padding = new Thickness(12, 10, 8, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock { Text = "AI 侧边助手", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 0);
        var close = new Button
        {
            Content = "\uE711",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 4, 8, 4)
        };
        Grid.SetColumn(close, 1);
        close.Click += (_, _) => aiLayer.Visibility = Visibility.Collapsed;
        header.Children.Add(title);
        header.Children.Add(close);
        Grid.SetRow(header, 0);

        aiInput = new TextBox { PlaceholderText = "向 AI 提问，Enter 发送…", Margin = new Thickness(10, 0, 6, 10) };
        var send = new Button { Content = "发送", Margin = new Thickness(0, 0, 10, 10), VerticalAlignment = VerticalAlignment.Bottom };
        var inputGrid = new Grid();
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inputGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(aiInput, 0);
        Grid.SetColumn(send, 1);
        inputGrid.Children.Add(aiInput);
        inputGrid.Children.Add(send);
        Grid.SetRow(inputGrid, 2);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(header);
        root.Children.Add(scroll);
        root.Children.Add(inputGrid);

        var drawer = new Border
        {
            Width = 360,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = (Brush)Application.Current.Resources["ControlFillColorDefaultBrush"],
            BorderBrush = (Brush)Application.Current.Resources["ControlStrokeColorDefaultBrush"],
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = root
        };

        // 覆盖在网页区域（RootGrid 第 3 行）右侧；层本身无背景，空白处点击穿透，不阻挡浏览。
        aiLayer = new Grid { Background = null, Visibility = Visibility.Collapsed };
        Grid.SetRow(aiLayer, 3);
        aiLayer.Children.Add(drawer);
        RootGrid.Children.Add(aiLayer);

        send.Click += (_, _) => AiSend();
        aiInput.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { e.Handled = true; AiSend(); }
        };
    }

    private FrameworkElement AddAiMessage(string role, string text)
    {
        bool user = role == "user";
        var bg = user
            ? (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"]
            : (Brush)Application.Current.Resources["ControlFillColorSecondaryBrush"];
        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 4),
            HorizontalAlignment = user ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = bg
        };
        var tb = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = user ? new SolidColorBrush(Microsoft.UI.Colors.White) : null
        };
        border.Child = tb;
        aiChatPanel.Children.Add(border);
        var sv = aiChatPanel.Parent as ScrollViewer;
        sv?.ChangeView(null, sv.ScrollableHeight, null);
        return border;
    }

    private async void AiSend()
    {
        var q = aiInput.Text?.Trim();
        if (string.IsNullOrEmpty(q)) return;
        if (!AiIsConfigured)
        {
            AddAiMessage("system", "尚未配置 AI 接口或密钥，助手未启用。请在“设置 → AI 侧边助手”填写接口地址与 API 密钥（或在首次使用向导中设置）；全部留空时不会发起任何请求。");
            return;
        }

        aiHistory.Add(("user", q));
        AddAiMessage("user", q);
        aiInput.Text = "";
        var thinking = AddAiMessage("assistant", "思考中…");
        try
        {
            string reply = await CallAiAsync();
            aiChatPanel.Children.Remove(thinking);
            aiHistory.Add(("assistant", reply));
            AddAiMessage("assistant", reply);
        }
        catch (Exception ex)
        {
            aiChatPanel.Children.Remove(thinking);
            AddAiMessage("system", "请求失败：" + ex.Message);
        }
    }

    private async Task<string> CallAiAsync()
    {
        var baseUrl = preferences.AiEndpoint.Trim();
        string url = baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl.TrimEnd('/') + "/chat/completions";

        var payload = new
        {
            model = string.IsNullOrWhiteSpace(preferences.AiModel) ? "gpt-4o-mini" : preferences.AiModel.Trim(),
            messages = aiHistory.Select(m => new { role = m.role, content = m.content }).ToArray(),
            stream = false
        };
        string json = JsonSerializer.Serialize(payload);

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + preferences.AiApiKey);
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
