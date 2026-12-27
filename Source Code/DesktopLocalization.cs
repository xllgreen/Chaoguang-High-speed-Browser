using System.Globalization;
using System.Text.Json;

namespace Chaoguang.Desktop;

/// <summary>
/// 轻量界面本地化：首次进入向导与核心界面支持简体中文 / 繁體中文 / English / 日本語。
/// 语言选择写入 preferences.json，并同步到 .NET UI 文化、Windows 应用语言与 CEF 内核 Locale。
/// </summary>
internal static class AppLanguage
{
    public static readonly string[] Codes = { "zh-CN", "zh-TW", "en-US", "ja-JP" };
    public static readonly string[] DisplayNames = { "简体中文", "繁體中文", "English", "日本語" };

    private static string current = "zh-CN";

    public static string Current => current;

    public static string NativeName => DisplayNames[Math.Max(0, Array.IndexOf(Codes, current))];

    public static int IndexOf(string code)
    {
        int index = Array.IndexOf(Codes, code ?? "");
        return index < 0 ? 0 : index;
    }

    public static string CodeOf(int index) => Codes[Math.Clamp(index, 0, Codes.Length - 1)];

    /// <summary>从偏好文件预读语言，必须在 CEF 初始化前调用。</summary>
    public static void LoadFromPreferences()
    {
        try
        {
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ChaoguangHighSpeedBrowser", "preferences.json");
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("Language", out var prop) && prop.ValueKind == JsonValueKind.String)
                {
                    string code = prop.GetString();
                    if (Array.IndexOf(Codes, code ?? "") >= 0) current = code;
                }
            }
        }
        catch { }
        ApplyCultureOnly(current);
    }

    public static void Apply(string code)
    {
        if (Array.IndexOf(Codes, code ?? "") < 0) code = "zh-CN";
        current = code;
        ApplyCultureOnly(code);
    }

    private static void ApplyCultureOnly(string code)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(code);
            CultureInfo.CurrentUICulture = culture;
            CultureInfo.DefaultThreadCurrentUICulture = culture;
        }
        catch { }
        try { Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = code; } catch { }
    }

    public static string T(string key)
    {
        if (Overrides.TryGetValue(current, out var dict) && dict.TryGetValue(key, out var localized))
            return localized;
        return Base.TryGetValue(key, out var fallback) ? fallback : key;
    }

    private static readonly Dictionary<string, Dictionary<string, string>> Overrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zh-TW"] = new()
        {
            ["ui.brand"] = "晁光高速瀏覽器",
            ["ui.address.placeholder"] = "輸入網址或搜尋詞（Ctrl+L）",
            ["ui.back"] = "後退",
            ["ui.forward"] = "前進",
            ["ui.refresh"] = "重新整理",
            ["ui.home"] = "首頁",
            ["ui.siteinfo"] = "網站資訊",
            ["ui.go"] = "前往",
            ["ui.extensions"] = "擴充功能",
            ["ui.downloads"] = "下載",
            ["ui.bookmark"] = "收藏",
            ["ui.more"] = "更多與設定",
            ["ui.find.placeholder"] = "在頁面中尋找…",
            ["wizard.welcome.title"] = "晁光高速瀏覽器",
            ["wizard.welcome.tagline"] = "更快 · 更輕 · 由你掌控",
            ["wizard.start"] = "開始設定",
            ["wizard.skip"] = "跳過",
            ["wizard.back"] = "上一步",
            ["wizard.next"] = "下一步",
            ["wizard.finish"] = "完成",
            ["wizard.language.header"] = "介面語言",
            ["wizard.language.hint"] = "選擇後介面與網頁内核語言將同步切換",
            ["wizard.home.header"] = "首頁網址",
            ["wizard.home.preset"] = "快速選擇",
            ["wizard.home.invalid"] = "請輸入有效網址，例如 https://www.baidu.com/",
            ["wizard.search.header"] = "預設搜尋引擎",
            ["wizard.theme.header"] = "應用程式主題",
            ["wizard.theme.0"] = "跟隨系統",
            ["wizard.theme.1"] = "淺色",
            ["wizard.theme.2"] = "深色",
            ["wizard.startup.header"] = "啟動時",
            ["wizard.newtab.header"] = "新增分頁",
            ["wizard.bookmarks"] = "顯示書籤列",
            ["wizard.findbar"] = "啟用頁內尋找列",
            ["wizard.ai.enable"] = "啟用 AI 側邊助手",
            ["wizard.ai.endpoint"] = "介面位址",
            ["wizard.ai.key"] = "API 金鑰",
            ["wizard.ai.model"] = "模型名稱",
            ["wizard.done.status"] = "初次設定已完成，可隨時在「設定」中調整。",
            ["settings.language"] = "介面語言",
            ["settings.language.hint"] = "切換後立即生效，部分對話框將在下次開啟時使用新語言； Chromium 內核語言將在重新啟動瀏覽器後生效。",
            ["ui.zoom"] = "網頁縮放",
            ["ui.settings"] = "設定",
            ["ui.more.newtab"] = "新增分頁",
            ["ui.more.find"] = "頁面內尋找",
            ["ui.more.history"] = "歷史記錄",
            ["ui.more.bookmarks"] = "書籤",
            ["ui.more.downloads"] = "下載中心",
            ["ui.more.extensions"] = "擴充功能",
            ["ui.more.privacy"] = "隱私與安全",
            ["ui.more.about"] = "關於我們",
            ["dialog.allow"] = "允許",
            ["dialog.deny"] = "拒絕",
            ["dialog.cancel"] = "取消",
            ["dialog.close"] = "關閉",
            ["dialog.save"] = "儲存",
            ["toast.language.restart"] = "介面語言已切換；Chromium 內核語言將在重新啟動瀏覽器後生效。",
            ["wizard.startup.0"] = "開啟首頁",
            ["wizard.startup.1"] = "還原上次分頁",
            ["wizard.newtab.0"] = "開啟首頁",
            ["wizard.newtab.1"] = "空白頁",
            ["wizard.newtab.2"] = "由擴充功能控制",
            ["wizard.newtab.3"] = "內建快速撥號頁",
            ["wizard.search.0"] = "百度",
            ["wizard.search.1"] = "必應",
            ["wizard.search.2"] = "谷歌",
            ["wizard.search.3"] = "搜狗",
            ["wizard.search.4"] = "360",
        },
        ["en-US"] = new()
        {
            ["ui.brand"] = "Chaoguang High Speed Browser",
            ["ui.address.placeholder"] = "Search or enter web address (Ctrl+L)",
            ["ui.back"] = "Back",
            ["ui.forward"] = "Forward",
            ["ui.refresh"] = "Refresh",
            ["ui.home"] = "Home",
            ["ui.siteinfo"] = "Site information",
            ["ui.go"] = "Go",
            ["ui.extensions"] = "Extensions",
            ["ui.downloads"] = "Downloads",
            ["ui.bookmark"] = "Bookmark",
            ["ui.more"] = "More and settings",
            ["ui.find.placeholder"] = "Find in page…",
            ["wizard.welcome.title"] = "Chaoguang High Speed Browser",
            ["wizard.welcome.tagline"] = "Faster · Lighter · Yours",
            ["wizard.start"] = "Get started",
            ["wizard.skip"] = "Skip",
            ["wizard.back"] = "Back",
            ["wizard.next"] = "Next",
            ["wizard.finish"] = "Finish",
            ["wizard.language.header"] = "Interface language",
            ["wizard.language.hint"] = "Applies to both the interface and the Chromium engine.",
            ["wizard.home.header"] = "Homepage",
            ["wizard.home.preset"] = "Quick pick",
            ["wizard.home.invalid"] = "Enter a valid URL, e.g. https://www.bing.com/",
            ["wizard.search.header"] = "Default search engine",
            ["wizard.theme.header"] = "App theme",
            ["wizard.theme.0"] = "System default",
            ["wizard.theme.1"] = "Light",
            ["wizard.theme.2"] = "Dark",
            ["wizard.startup.header"] = "On startup",
            ["wizard.newtab.header"] = "New tab",
            ["wizard.bookmarks"] = "Show bookmarks bar",
            ["wizard.findbar"] = "Enable in-page find bar",
            ["wizard.ai.enable"] = "Enable AI side assistant",
            ["wizard.ai.endpoint"] = "Endpoint (OpenAI compatible)",
            ["wizard.ai.key"] = "API key",
            ["wizard.ai.model"] = "Model",
            ["wizard.done.status"] = "Setup complete. You can change these anytime in Settings.",
            ["settings.language"] = "Interface language",
            ["settings.language.hint"] = "Changes take effect immediately; some dialogs use the new language next time they open. The Chromium engine language takes effect after restarting the browser.",
            ["ui.zoom"] = "Page zoom",
            ["ui.settings"] = "Settings",
            ["ui.more.newtab"] = "New tab",
            ["ui.more.find"] = "Find in page",
            ["ui.more.history"] = "History",
            ["ui.more.bookmarks"] = "Bookmarks",
            ["ui.more.downloads"] = "Downloads",
            ["ui.more.extensions"] = "Extensions",
            ["ui.more.privacy"] = "Privacy and security",
            ["ui.more.about"] = "About us",
            ["dialog.allow"] = "Allow",
            ["dialog.deny"] = "Deny",
            ["dialog.cancel"] = "Cancel",
            ["dialog.close"] = "Close",
            ["dialog.save"] = "Save",
            ["toast.language.restart"] = "Interface language updated; Chromium engine language takes effect after restarting the browser.",
            ["wizard.startup.0"] = "Open homepage",
            ["wizard.startup.1"] = "Restore previous tabs",
            ["wizard.newtab.0"] = "Open homepage",
            ["wizard.newtab.1"] = "Blank page",
            ["wizard.newtab.2"] = "Controlled by an extension",
            ["wizard.newtab.3"] = "Built-in speed dial",
            ["wizard.search.0"] = "Baidu",
            ["wizard.search.1"] = "Bing",
            ["wizard.search.2"] = "Google",
            ["wizard.search.3"] = "Sogou",
            ["wizard.search.4"] = "360",
        },
        ["ja-JP"] = new()
        {
            ["ui.brand"] = "晁光高速ブラウザ",
            ["ui.address.placeholder"] = "検索または URL を入力 (Ctrl+L)",
            ["ui.back"] = "戻る",
            ["ui.forward"] = "進む",
            ["ui.refresh"] = "更新",
            ["ui.home"] = "ホーム",
            ["ui.siteinfo"] = "サイト情報",
            ["ui.go"] = "移動",
            ["ui.extensions"] = "拡張機能",
            ["ui.downloads"] = "ダウンロード",
            ["ui.bookmark"] = "ブックマーク",
            ["ui.more"] = "その他と設定",
            ["ui.find.placeholder"] = "ページ内を検索…",
            ["wizard.welcome.title"] = "晁光高速ブラウザ",
            ["wizard.welcome.tagline"] = "より速く · より軽く · あなたの手に",
            ["wizard.start"] = "はじめる",
            ["wizard.skip"] = "スキップ",
            ["wizard.back"] = "戻る",
            ["wizard.next"] = "次へ",
            ["wizard.finish"] = "完了",
            ["wizard.language.header"] = "表示言語",
            ["wizard.language.hint"] = "画面と Chromium エンジンの言語が同時に切り替わります。",
            ["wizard.home.header"] = "ホームページ",
            ["wizard.home.preset"] = "クイック選択",
            ["wizard.home.invalid"] = "有効な URL を入力してください（例: https://www.google.com/）",
            ["wizard.search.header"] = "既定の検索エンジン",
            ["wizard.theme.header"] = "テーマ",
            ["wizard.theme.0"] = "システムに合わせる",
            ["wizard.theme.1"] = "ライト",
            ["wizard.theme.2"] = "ダーク",
            ["wizard.startup.header"] = "起動時",
            ["wizard.newtab.header"] = "新しいタブ",
            ["wizard.bookmarks"] = "ブックマークバーを表示",
            ["wizard.findbar"] = "ページ内検索バーを有効にする",
            ["wizard.ai.enable"] = "AI サイドアシスタントを有効にする",
            ["wizard.ai.endpoint"] = "API エンドポイント",
            ["wizard.ai.key"] = "API キー",
            ["wizard.ai.model"] = "モデル名",
            ["wizard.done.status"] = "初期設定が完了しました。設定からいつでも変更できます。",
            ["settings.language"] = "表示言語",
            ["settings.language.hint"] = "変更はすぐに反映されます。一部のダイアログは次回表示時に切り替わります。Chromium エンジンの言語はブラウザ再起動後に反映されます。",
            ["ui.zoom"] = "ページ拡大縮小",
            ["ui.settings"] = "設定",
            ["ui.more.newtab"] = "新しいタブ",
            ["ui.more.find"] = "ページ内を検索",
            ["ui.more.history"] = "履歴",
            ["ui.more.bookmarks"] = "ブックマーク",
            ["ui.more.downloads"] = "ダウンロード",
            ["ui.more.extensions"] = "拡張機能",
            ["ui.more.privacy"] = "プライバシーとセキュリティ",
            ["ui.more.about"] = "私たちについて",
            ["dialog.allow"] = "許可",
            ["dialog.deny"] = "拒否",
            ["dialog.cancel"] = "キャンセル",
            ["dialog.close"] = "閉じる",
            ["dialog.save"] = "保存",
            ["toast.language.restart"] = "表示言語を変更しました。Chromium エンジンの言語はブラウザ再起動後に反映されます。",
            ["wizard.startup.0"] = "ホームページを開く",
            ["wizard.startup.1"] = "前回のタブを復元",
            ["wizard.newtab.0"] = "ホームページを開く",
            ["wizard.newtab.1"] = "空白ページ",
            ["wizard.newtab.2"] = "拡張機能が制御",
            ["wizard.newtab.3"] = "内蔵クイックダイヤル",
            ["wizard.search.0"] = "Baidu",
            ["wizard.search.1"] = "Bing",
            ["wizard.search.2"] = "Google",
            ["wizard.search.3"] = "Sogou",
            ["wizard.search.4"] = "360",
        }
    };

    private static readonly Dictionary<string, string> Base = new()
    {
        ["ui.brand"] = "晁光高速浏览器",
        ["ui.address.placeholder"] = "输入网址或搜索词（Ctrl+L）",
        ["ui.back"] = "后退",
        ["ui.forward"] = "前进",
        ["ui.refresh"] = "刷新",
        ["ui.home"] = "主页",
        ["ui.siteinfo"] = "站点信息",
        ["ui.go"] = "前往",
        ["ui.zoom"] = "网页缩放",
        ["ui.extensions"] = "扩展",
        ["ui.downloads"] = "下载",
        ["ui.bookmark"] = "收藏",
        ["ui.more"] = "更多与设置",
        ["ui.find.placeholder"] = "在页面中查找…",
        ["wizard.welcome.title"] = "晁光高速浏览器",
        ["wizard.welcome.tagline"] = "更快 · 更轻 · 由你掌控",
        ["wizard.start"] = "开始设置",
        ["wizard.skip"] = "跳过",
        ["wizard.back"] = "上一步",
        ["wizard.next"] = "下一步",
        ["wizard.finish"] = "完成",
        ["wizard.language.header"] = "界面语言",
        ["wizard.language.hint"] = "选择后界面与内核语言将同步切换",
        ["wizard.home.header"] = "主页地址",
        ["wizard.home.preset"] = "快速选择",
        ["wizard.home.invalid"] = "请输入有效网址，例如 https://www.baidu.com/（可省略 https://）。",
        ["wizard.search.header"] = "默认搜索引擎",
        ["wizard.theme.header"] = "应用主题",
        ["wizard.theme.0"] = "跟随系统",
        ["wizard.theme.1"] = "浅色",
        ["wizard.theme.2"] = "深色",
        ["wizard.startup.header"] = "启动时",
        ["wizard.newtab.header"] = "新建标签页",
        ["wizard.bookmarks"] = "显示书签栏",
        ["wizard.findbar"] = "启用页面内悬浮查找条",
        ["wizard.ai.enable"] = "启用 AI 侧边助手",
        ["wizard.ai.endpoint"] = "接口地址（OpenAI 兼容）",
        ["wizard.ai.key"] = "API 密钥",
        ["wizard.ai.model"] = "模型名称",
        ["wizard.done.status"] = "首次设置已完成，可随时在“设置”中调整。",
        ["settings.language"] = "界面语言",
        ["settings.language.hint"] = "切换后立即生效，部分对话框将在下次打开时使用新语言；Chromium 内核语言将在重启浏览器后生效。",
        ["ui.settings"] = "设置",
        ["ui.more.newtab"] = "新建标签页",
        ["ui.more.find"] = "页面内查找",
        ["ui.more.history"] = "历史记录",
        ["ui.more.bookmarks"] = "书签",
        ["ui.more.downloads"] = "下载中心",
        ["ui.more.extensions"] = "扩展",
        ["ui.more.privacy"] = "隐私与安全",
        ["ui.more.about"] = "关于我们",
        ["dialog.allow"] = "允许",
        ["dialog.deny"] = "拒绝",
        ["dialog.cancel"] = "取消",
        ["dialog.close"] = "关闭",
        ["dialog.save"] = "保存",
        ["toast.language.restart"] = "界面语言已切换；Chromium 内核语言将在重启浏览器后生效。",
        ["wizard.startup.0"] = "打开主页",
        ["wizard.startup.1"] = "恢复上次标签页",
        ["wizard.newtab.0"] = "打开主页",
        ["wizard.newtab.1"] = "空白页",
        ["wizard.newtab.2"] = "由扩展控制（如有）",
        ["wizard.newtab.3"] = "内置快速拨号页",
        ["wizard.search.0"] = "百度",
        ["wizard.search.1"] = "必应",
        ["wizard.search.2"] = "谷歌",
        ["wizard.search.3"] = "搜狗",
        ["wizard.search.4"] = "360",
    };
}
