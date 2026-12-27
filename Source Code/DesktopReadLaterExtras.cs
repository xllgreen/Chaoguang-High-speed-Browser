using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Chaoguang.Desktop;

// ===================== 稍后读：网页快照、PDF 导出、本地知识库问答 =====================
public sealed partial class MainWindow
{
    private async Task SavePageSnapshotAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("网页快照", "没有打开的网页。"); return; }
        try
        {
            string html = await core.ExecuteScriptAsync("document.documentElement ? document.documentElement.outerHTML : ''");
            if (string.IsNullOrWhiteSpace(html)) html = "";
            // ExecuteScriptAsync 返回 JSON 字符串，需解包
            if (html.StartsWith("\"") && html.EndsWith("\"")) html = JsonSerializer.Deserialize<string>(html) ?? html;
            if (string.IsNullOrWhiteSpace(html)) { await ShowMessageAsync("网页快照", "未能获取页面 HTML。"); return; }
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "snapshot", SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads };
            picker.FileTypeChoices.Add("HTML 单文件", new System.Collections.Generic.List<string> { ".html" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.CurrentWindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            await File.WriteAllTextAsync(file.Path, html);
            Status.Text = "已保存网页快照：" + file.Path;
        }
        catch (Exception ex) { await ShowMessageAsync("网页快照失败", ex.Message); }
    }

    private async Task ExportCurrentPagePdfAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("导出 PDF", "没有打开的网页。"); return; }
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = "page", SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads };
            picker.FileTypeChoices.Add("PDF", new System.Collections.Generic.List<string> { ".pdf" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.CurrentWindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            using var stream = await file.OpenStreamForWriteAsync();
            await core.PrintToPdfAsync(file.Path, null);
            Status.Text = "已导出 PDF：" + file.Path;
        }
        catch (Exception ex) { await ShowMessageAsync("导出 PDF 失败", ex.Message); }
    }

    private async Task ReadLaterAskAiAsync()
    {
        var all = ReadLaterStore.Load();
        if (all.Count == 0) { await ShowMessageAsync("本地知识库问答", "稍后读为空，请先保存网页。"); return; }
        if (!AiIsConfigured) { await ShowMessageAsync("本地知识库问答", "尚未配置可用的 AI 接口。请在“设置 → AI”中添加接口地址、密钥与模型。"); return; }
        var qBox = new TextBox { PlaceholderText = "例如：这些文章里关于 X 的共同结论是什么？", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60 };
        var ansBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 160, FontSize = 13 };
        var send = new Button { Content = "提问" };
        var panel = new StackPanel { Spacing = 8, Width = 560 };
        panel.Children.Add(new TextBlock { Text = "基于已保存的稍后读（标题/正文/笔记）检索相关条目，引用来源送入 AI 生成回答。不内置密钥；仅在你配置了接口时才发起请求。", TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(qBox);
        panel.Children.Add(send);
        panel.Children.Add(new TextBlock { Text = "回答", Opacity = 0.7, FontSize = 12 });
        panel.Children.Add(ansBox);

        send.Click += async (_, _) =>
        {
            string q = (qBox.Text ?? "").Trim();
            if (q.Length == 0) return;
            // 简单相关性排序：按查询词命中数 + 标题加权
            var terms = q.Split(new[] { ' ', '，', '。', ',', '.', '、', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            var ranked = all.Select(it =>
            {
                string blob = (it.Title + "\n" + (it.Notes ?? "") + "\n" + it.Content + "\n" + it.Url).ToLowerInvariant();
                int score = terms.Sum(t => { int c = 0, idx = 0; while ((idx = blob.IndexOf(t.ToLowerInvariant(), idx, StringComparison.Ordinal)) >= 0) { c++; idx += t.Length; } return c; });
                if ((it.Title ?? "").ToLowerInvariant().Contains(q.ToLowerInvariant())) score += 5;
                return new { Item = it, Score = score };
            }).OrderByDescending(x => x.Score).Take(5).Where(x => x.Score > 0).ToList();
            if (ranked.Count == 0) ranked = all.Take(3).Select(it => new { Item = it, Score = 0 }).ToList();

            var ctx = new StringBuilder();
            foreach (var r in ranked)
            {
                ctx.AppendLine("【来源：" + r.Item.Title + "】" + r.Item.Url);
                string body = string.IsNullOrWhiteSpace(r.Item.Notes) ? r.Item.Content : (r.Item.Notes + "\n" + r.Item.Content);
                if (body.Length > 1200) body = body.Substring(0, 1200) + "…";
                ctx.AppendLine(body);
                ctx.AppendLine();
            }
            var prov = AiDefaultProvider();
            if (prov == null) { ansBox.Text = "没有可用接口。"; return; }
            string model = prov.Models?.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? "";
            if (string.IsNullOrWhiteSpace(model)) { ansBox.Text = "所选接口未填写模型。"; return; }
            var msgs = new System.Collections.Generic.List<AiMsg>
            {
                new AiMsg { Role = "system", Content = "你是知识库问答助手。仅基于给定来源回答，回答末尾用【来源：标题】列出引用。来源不足时明确说不知道。" },
                new AiMsg { Role = "user", Content = "问题：" + q + "\n\n来源：\n" + ctx.ToString() }
            };
            ansBox.Text = "正在生成…";
            try
            {
                string reply = await CallAiAsync(prov, model, msgs);
                ansBox.Text = string.IsNullOrWhiteSpace(reply) ? "（接口返回为空）" : reply;
            }
            catch (Exception ex) { ansBox.Text = "失败：" + ex.Message; }
        };

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "本地知识库问答（稍后读）",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560, Width = 580 },
            CloseButtonText = "关闭"
        };
        await dlg.ShowAsync();
    }

    // 完整网页归档：CDP Page.captureSnapshot 返回包含图片/样式等子资源的 MHTML 单文件，断链后仍可离线打开。
    private async Task SavePageMhtmlAsync()
    {
        var core = Browser?.CoreWebView2;
        if (core == null) { await ShowMessageAsync("网页归档", "没有打开的网页。"); return; }
        try
        {
            string result = await core.CallDevToolsProtocolMethodAsync("Page.captureSnapshot", "{}");
            string mhtml = "";
            try
            {
                using var doc = JsonDocument.Parse(result);
                if (doc.RootElement.TryGetProperty("data", out var dataEl)) mhtml = dataEl.GetString() ?? "";
            }
            catch { }
            if (string.IsNullOrWhiteSpace(mhtml)) { await ShowMessageAsync("网页归档", "未能生成 MHTML 快照（当前页面可能不支持）。"); return; }

            var picker = new Windows.Storage.Pickers.FileSavePicker
            {
                SuggestedFileName = "archive",
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads
            };
            picker.FileTypeChoices.Add("MHTML 网页归档", new System.Collections.Generic.List<string> { ".mht", ".mhtml" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, App.CurrentWindowHandle);
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            await File.WriteAllTextAsync(file.Path, mhtml);
            Status.Text = "已保存完整网页归档（MHTML）：" + file.Path;
        }
        catch (Exception ex) { await ShowMessageAsync("保存 MHTML 失败", ex.Message); }
    }
}