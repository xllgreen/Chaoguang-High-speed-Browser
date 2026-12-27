using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Chaoguang.Desktop.Cef;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chaoguang.Desktop;

// ===================== 用户脚本 / 网址改写（默认关闭，可审计） =====================
internal sealed class Userscript
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Match { get; set; } = "*://*/*"; // 简单通配：* 匹配任意字符，含 :// 与 /
    public bool Enabled { get; set; } = false;
    public string RunAt { get; set; } = "document-end"; // document-start | document-end
    public string Code { get; set; } = "";
}

internal sealed class UrlRewriteRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = false;
    public string Pattern { get; set; } = ""; // 简单包含/通配：* 匹配任意
    public string Replacement { get; set; } = "";
}

internal static class UserscriptStore
{
    private static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser");
    private static string ScriptPath => Path.Combine(Dir, "userscripts.json");
    private static string RewritePath => Path.Combine(Dir, "url-rewrites.json");
    private static readonly object Gate = new();

    public static List<Userscript> LoadScripts() { lock (Gate) { try { if (!File.Exists(ScriptPath)) return new(); var l = JsonSerializer.Deserialize<List<Userscript>>(File.ReadAllText(ScriptPath)); return l ?? new(); } catch { return new(); } } }
    public static void SaveScripts(List<Userscript> list) { lock (Gate) { try { Directory.CreateDirectory(Dir); File.WriteAllText(ScriptPath, JsonSerializer.Serialize(list)); } catch (Exception ex) { AppLog.Write("USERSRIPT", ex.Message); } } }
    public static List<UrlRewriteRule> LoadRewrites() { lock (Gate) { try { if (!File.Exists(RewritePath)) return new(); var l = JsonSerializer.Deserialize<List<UrlRewriteRule>>(File.ReadAllText(RewritePath)); return l ?? new(); } catch { return new(); } } }
    public static void SaveRewrites(List<UrlRewriteRule> list) { lock (Gate) { try { Directory.CreateDirectory(Dir); File.WriteAllText(RewritePath, JsonSerializer.Serialize(list)); } catch (Exception ex) { AppLog.Write("USERSRIPT", ex.Message); } } }

    public static bool Match(string pattern, string url)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        if (pattern == "*") return true;
        // 通配 -> 正则
        try
        {
            string re = "^" + Regex.Escape(pattern).Replace("\\*", ".*") + "$";
            return Regex.IsMatch(url ?? "", re, RegexOptions.IgnoreCase);
        }
        catch { return false; }
    }
}

public sealed partial class MainWindow
{
    // 每个 core 已注册的用户脚本“文档创建脚本”ID 列表（脚本变更后先移除旧注册再重新注册）。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, System.Collections.Generic.List<string>> __cgUserRegIds = new();

    /// <summary>为单个脚本生成在文档创建时注入的引导：JS 侧按 match 通配匹配当前 URL，并区分 document-start / document-end。</summary>
    private static string BuildOneScriptBootstrap(Userscript s)
    {
        string matchJson = JsonSerializer.Serialize(string.IsNullOrWhiteSpace(s.Match) ? "*://*/*" : s.Match.Trim());
        string nameJson = JsonSerializer.Serialize(s.Name ?? "");
        string code = s.Code ?? "";
        bool docStart = string.Equals(s.RunAt, "document-start", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        sb.AppendLine("(function(){try{");
        sb.AppendLine("var __m=" + matchJson + ", __n=" + nameJson + ";");
        // 通配 -> 正则：转义正则元字符（* 除外），再把 * 变成 .*；与 C# UserscriptStore.Match 语义一致。
        sb.AppendLine(@"function __esc(s){var sp='.+?^${}()|[]\\',o='';for(var i=0;i<s.length;i++){var c=s[i];if(sp.indexOf(c)>=0){o+='\\'+c;}else{o+=c;}}return o;}");
        sb.AppendLine(@"function __wild(p,u){try{var seg=String(p==null?'':p).split('*').map(__esc);return new RegExp('^'+seg.join('.*')+'$','i').test(u||'');}catch(e){return false;}}");
        sb.AppendLine("if(!__wild(__m, location.href)){return;}");
        sb.AppendLine("function __run(){try{var __gm_info={name:__n,match:__m};(function(){");
        sb.AppendLine(code);
        sb.AppendLine("})();}catch(e){try{console.warn('用户脚本 '+__n+' 执行失败:',e);}catch(_){}}}");
        if (docStart)
        {
            sb.AppendLine("__run();");
        }
        else
        {
            // AddScriptToExecuteOnDocumentCreated 在文档开始时运行，此时 DOM 仍在加载；document-end 延迟到 DOMContentLoaded。
            sb.AppendLine("if(document.readyState==='loading'){document.addEventListener('DOMContentLoaded',__run);}else{__run();}");
        }
        sb.AppendLine("}catch(e){}})();");
        return sb.ToString();
    }

    /// <summary>把所有已启用用户脚本注册到指定 core（每个脚本独立注册，单脚本语法/运行错误不影响其它脚本）；会先移除该 core 的旧注册。</summary>
    private static async Task RegisterUserscriptsAsync(CoreWebView2 core)
    {
        if (core == null) return;
        try
        {
            if (__cgUserRegIds.TryGetValue(core, out var oldIds))
            {
                foreach (var id in oldIds) { try { core.RemoveScriptToExecuteOnDocumentCreated(id); } catch { } }
                __cgUserRegIds.Remove(core);
            }
            var ids = new System.Collections.Generic.List<string>();
            if (MainWindow.Current != null && !MainWindow.Current.AllowGlobalUserScripts) return;
            var scripts = UserscriptStore.LoadScripts().Where(x => x.Enabled).ToList();
            foreach (var s in scripts)
            {
                try
                {
                    string bs = BuildOneScriptBootstrap(s);
                    if (string.IsNullOrWhiteSpace(bs)) continue;
                    string id = await core.AddScriptToExecuteOnDocumentCreatedAsync(bs);
                    if (!string.IsNullOrEmpty(id)) ids.Add(id);
                }
                catch (Exception ex) { AppLog.Write("USERSCRIPT", "注册脚本 “" + (s.Name ?? "") + "” 失败：" + ex.Message); }
            }
            __cgUserRegIds.Remove(core);
            try { __cgUserRegIds.Add(core, ids); } catch { }
        }
        catch (Exception ex) { AppLog.Write("USERSCRIPT", "重新注册失败：" + ex.Message); }
    }

    private async Task ShowUserscriptsAsync()
    {
        var scripts = UserscriptStore.LoadScripts();
        var rewrites = UserscriptStore.LoadRewrites();
        var root = new StackPanel { Spacing = 10, Width = 620 };
        root.Children.Add(new TextBlock
        {
            Text = "用户脚本默认关闭：仅你手动添加并启用的脚本才会注入。脚本在页面上下文运行（非强沙箱），请只运行可信代码；匹配规则支持 * 通配。网址改写规则在导航时应用。",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.75, FontSize = 12
        });

        var tabs = new TabView { Height = 420 };
        // ---- 脚本页 ----
        var scriptList = new StackPanel { Spacing = 6 };
        void RebuildScripts()
        {
            scriptList.Children.Clear();
            var all = UserscriptStore.LoadScripts();
            if (all.Count == 0) { scriptList.Children.Add(new TextBlock { Text = "还没有脚本。点击“新建脚本”添加。", Opacity = 0.6 }); return; }
            foreach (var s in all)
            {
                var cap = s;
                var row = new StackPanel { Spacing = 4, Margin = new Thickness(0, 4, 0, 4) };
                var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var toggle = new ToggleSwitch { IsOn = s.Enabled, Header = s.Name + "  (" + s.Match + ")" };
                toggle.Toggled += (_, _) => { var cur = UserscriptStore.LoadScripts(); var f = cur.FirstOrDefault(x => x.Id == cap.Id); if (f != null) { f.Enabled = toggle.IsOn; UserscriptStore.SaveScripts(cur); } };
                var edit = new Button { Content = "编辑" };
                edit.Click += async (_, _) => await EditScriptAsync(cap);
                var del = new Button { Content = "删除" };
                del.Click += (_, _) => { var cur = UserscriptStore.LoadScripts(); cur.RemoveAll(x => x.Id == cap.Id); UserscriptStore.SaveScripts(cur); RebuildScripts(); };
                head.Children.Add(toggle); head.Children.Add(edit); head.Children.Add(del);
                row.Children.Add(head);
                scriptList.Children.Add(row);
            }
        }
        RebuildScripts();
        var newScript = new Button { Content = "新建脚本" };
        newScript.Click += async (_, _) => await EditScriptAsync(null);
        var scriptPage = new ScrollViewer { Content = new StackPanel { Spacing = 8, Children = { scriptList, newScript } } };
        tabs.TabItems.Add(new TabViewItem { Header = "用户脚本", Content = scriptPage });

        // ---- 改写页 ----
        var rewriteList = new StackPanel { Spacing = 6 };
        void RebuildRewrites()
        {
            rewriteList.Children.Clear();
            var all = UserscriptStore.LoadRewrites();
            if (all.Count == 0) { rewriteList.Children.Add(new TextBlock { Text = "还没有改写规则。", Opacity = 0.6 }); return; }
            foreach (var r in all)
            {
                var cap = r;
                var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 4) };
                var toggle = new ToggleSwitch { IsOn = r.Enabled, Header = (r.Name + "  " + r.Pattern + " → " + r.Replacement) };
                toggle.Toggled += (_, _) => { var cur = UserscriptStore.LoadRewrites(); var f = cur.FirstOrDefault(x => x.Id == cap.Id); if (f != null) { f.Enabled = toggle.IsOn; UserscriptStore.SaveRewrites(cur); } };
                var del = new Button { Content = "删除" };
                del.Click += (_, _) => { var cur = UserscriptStore.LoadRewrites(); cur.RemoveAll(x => x.Id == cap.Id); UserscriptStore.SaveRewrites(cur); RebuildRewrites(); };
                head.Children.Add(toggle); head.Children.Add(del);
                rewriteList.Children.Add(head);
            }
        }
        RebuildRewrites();
        var newRewrite = new Button { Content = "新建改写规则" };
        newRewrite.Click += async (_, _) => await EditRewriteAsync(null);
        var rewritePage = new ScrollViewer { Content = new StackPanel { Spacing = 8, Children = { rewriteList, newRewrite } } };
        tabs.TabItems.Add(new TabViewItem { Header = "网址改写", Content = rewritePage });

        root.Children.Add(tabs);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "用户脚本与网址改写（默认关闭）",
            Content = new ScrollViewer { Content = root, MaxHeight = 560, Width = 660 },
            CloseButtonText = "关闭"
        };
        await dlg.ShowAsync();

        // 脚本内容、启用状态可能已变更：把最新脚本重新注册到所有已打开标签，立即生效（含已休眠标签恢复时）。
        try
        {
            foreach (var t in browserTabs)
            {
                var c = t.View?.CoreWebView2;
                if (c != null) await RegisterUserscriptsAsync(c);
            }
        }
        catch (Exception ex) { AppLog.Write("USERSCRIPT", "重新注册到已打开标签失败：" + ex.Message); }
    }

    private async Task EditScriptAsync(Userscript existing)
    {
        var nameBox = new TextBox { Text = existing?.Name ?? "", PlaceholderText = "脚本名称" };
        var matchBox = new TextBox { Text = existing?.Match ?? "*://*/*", PlaceholderText = "匹配规则，如 *://example.com/*" };
        var runAt = new ComboBox(); runAt.Items.Add("document-end"); runAt.Items.Add("document-start"); runAt.SelectedIndex = (existing?.RunAt == "document-start") ? 1 : 0;
        var codeBox = new TextBox { Text = existing?.Code ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"), MinHeight = 200, FontSize = 12 };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(nameBox); panel.Children.Add(matchBox); panel.Children.Add(runAt); panel.Children.Add(codeBox);
        var dlg = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = existing == null ? "新建脚本" : "编辑脚本", Content = new ScrollViewer { Content = panel, MaxHeight = 520, Width = 620 }, PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var list = UserscriptStore.LoadScripts();
        if (existing == null)
        {
            list.Add(new Userscript { Name = nameBox.Text?.Trim() ?? "", Match = string.IsNullOrWhiteSpace(matchBox.Text) ? "*://*/*" : matchBox.Text.Trim(), RunAt = runAt.SelectedItem?.ToString() ?? "document-end", Code = codeBox.Text ?? "", Enabled = false });
        }
        else
        {
            var f = list.FirstOrDefault(x => x.Id == existing.Id);
            if (f != null) { f.Name = nameBox.Text?.Trim() ?? f.Name; f.Match = string.IsNullOrWhiteSpace(matchBox.Text) ? f.Match : matchBox.Text.Trim(); f.RunAt = runAt.SelectedItem?.ToString() ?? f.RunAt; f.Code = codeBox.Text ?? ""; }
        }
        UserscriptStore.SaveScripts(list);
        Status.Text = "用户脚本已保存（默认关闭，需在列表中启用）。";
    }

    private async Task EditRewriteAsync(UrlRewriteRule existing)
    {
        var nameBox = new TextBox { Text = existing?.Name ?? "", PlaceholderText = "规则名称" };
        var patBox = new TextBox { Text = existing?.Pattern ?? "", PlaceholderText = "匹配（通配 *）" };
        var repBox = new TextBox { Text = existing?.Replacement ?? "", PlaceholderText = "替换为" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(nameBox); panel.Children.Add(patBox); panel.Children.Add(repBox);
        var dlg = new ContentDialog { XamlRoot = PageArea.XamlRoot, Title = existing == null ? "新建改写规则" : "编辑改写规则", Content = panel, PrimaryButtonText = "保存", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Primary };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var list = UserscriptStore.LoadRewrites();
        if (existing == null) list.Add(new UrlRewriteRule { Name = nameBox.Text?.Trim() ?? "", Pattern = patBox.Text?.Trim() ?? "", Replacement = repBox.Text ?? "", Enabled = false });
        else { var f = list.FirstOrDefault(x => x.Id == existing.Id); if (f != null) { f.Name = nameBox.Text?.Trim() ?? f.Name; f.Pattern = patBox.Text?.Trim() ?? f.Pattern; f.Replacement = repBox.Text ?? f.Replacement; } }
        UserscriptStore.SaveRewrites(list);
        Status.Text = "网址改写规则已保存（默认关闭）。";
    }

    // 在导航前应用网址改写（返回 null 表示不改写）
    public string ApplyUrlRewrite(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        foreach (var r in UserscriptStore.LoadRewrites().Where(x => x.Enabled))
        {
            if (UserscriptStore.Match(r.Pattern, url)) return (r.Replacement ?? "").Replace("*", url);
        }
        return url;
    }

    // 网址改写循环保护：记录每个 core 最近一次“改写产生的目标地址”，该地址再次触发 NavigationStarting 时直接放行，避免反复改写。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, RewriteGuard> __cgRewriteGuards = new();
    private sealed class RewriteGuard { public string LastTarget; }

    /// <summary>挂到每个标签 core：导航前应用已启用的网址改写规则，并注册用户脚本注入。由 WirePageFeatures 对每个标签调用一次。</summary>
    public void AttachUserscriptNavigation(CoreWebView2 core)
    {
        if (core == null) return;

        core.NavigationStarting += (s, args) =>
        {
            try
            {
                if (!Uri.TryCreate(args.Uri, UriKind.Absolute, out var u)) return;
                if (u.Scheme != "http" && u.Scheme != "https") return;

                __cgRewriteGuards.TryGetValue(core, out var st);
                if (st != null && !string.IsNullOrEmpty(st.LastTarget) &&
                    string.Equals(st.LastTarget, args.Uri, StringComparison.OrdinalIgnoreCase))
                {
                    st.LastTarget = null; // 这是上一次改写产生的新地址，放行，避免循环
                    return;
                }

                string rewritten = ApplyUrlRewrite(args.Uri);
                if (string.IsNullOrWhiteSpace(rewritten) ||
                    string.Equals(rewritten, args.Uri, StringComparison.Ordinal)) return;
                if (!Uri.TryCreate(rewritten, UriKind.Absolute, out var ru) ||
                    (ru.Scheme != "http" && ru.Scheme != "https")) return;

                args.Cancel = true;
                if (st == null)
                {
                    st = new RewriteGuard();
                    try { __cgRewriteGuards.Add(core, st); } catch { }
                }
                st.LastTarget = rewritten;
                core.Navigate(rewritten);
            }
            catch (Exception ex) { AppLog.Write("REWRITE", "网址改写失败：" + ex.Message); }
        };

        // 用户脚本通过文档创建脚本注入（document-start/end 均支持）；注册一次即可对后续所有导航生效。
        _ = RegisterUserscriptsAsync(core);
    }
}