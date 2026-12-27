using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chaoguang.Desktop;

internal static class Totp
{
    // RFC 6238 / RFC 4226 (TOTP, SHA-1, 30s, 6 位)
    public static string Compute(string base32Secret)
    {
        if (string.IsNullOrWhiteSpace(base32Secret)) return "";
        try
        {
            byte[] key = Base32Decode(base32Secret);
            long t = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
            byte[] counter = BitConverter.GetBytes(t);
            if (BitConverter.IsLittleEndian) Array.Reverse(counter);
            using var hmac = new System.Security.Cryptography.HMACSHA1(key);
            byte[] hash = hmac.ComputeHash(counter);
            int off = hash[hash.Length - 1] & 0x0F;
            int code = ((hash[off] & 0x7F) << 24) | ((hash[off + 1] & 0xFF) << 16) | ((hash[off + 2] & 0xFF) << 8) | (hash[off + 3] & 0xFF);
            return (code % 1000000).ToString("D6");
        }
        catch { return ""; }
    }
    public static int SecondsRemaining() => 30 - (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 30);

    private static byte[] Base32Decode(string s)
    {
        s = s.Trim().ToUpperInvariant().Replace(" ", "").Replace("-", "");
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        int buffer = 0, bitsLeft = 0;
        var result = new System.Collections.Generic.List<byte>();
        foreach (char c in s)
        {
            if (c == '=') break;
            int val = alphabet.IndexOf(c);
            if (val < 0) throw new FormatException("非法 Base32 字符。");
            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8)
            {
                bitsLeft -= 8;
                result.Add((byte)((buffer >> bitsLeft) & 0xFF));
            }
        }
        return result.ToArray();
    }
}

// ===================== 验证器（TOTP）与密码库安全审计 =====================
public sealed partial class MainWindow
{
    private async Task ShowTotpAuditAsync()
    {
        if (!PasswordVault.HasVault)
        {
            await ShowMessageAsync("验证器与安全审计", "尚未创建密码保险库。请先在“设置 → 密码管理器”中创建保险库并解锁后再使用此功能。");
            return;
        }
        if (!PasswordVault.IsUnlocked)
        {
            await ShowMessageAsync("验证器与安全审计", "密码保险库当前已锁定。请先在“设置 → 密码管理器”中解锁后再使用此功能。");
            return;
        }
        var entries = PasswordVault.GetEntries();
        var root = new StackPanel { Spacing = 10, Width = 520 };
        root.Children.Add(new TextBlock
        {
            Text = "为密码库条目设置 TOTP 共享密钥（Base32）后，可在此查看 6 位动态验证码（30 秒）；“安全审计”会检查弱密码/重复密码并列出。Passkey/WebAuthn 需要系统级桥接，当前解包版暂不支持。",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.75,
            FontSize = 12
        });

        // TOTP 列表
        var totpList = new StackPanel { Spacing = 6 };
        void RebuildTotp()
        {
            totpList.Children.Clear();
            var nowEntries = PasswordVault.GetEntries();
            var withSecret = nowEntries.Where(e => !string.IsNullOrWhiteSpace(e.TotpSecret)).ToList();
            if (withSecret.Count == 0)
            {
                totpList.Children.Add(new TextBlock { Text = "还没有启用两步验证的条目。在下方选择条目并填入共享密钥即可启用。", Opacity = 0.6, TextWrapping = TextWrapping.Wrap });
                return;
            }
            foreach (var e in withSecret)
            {
                var code = Totp.Compute(e.TotpSecret);
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel { Spacing = 0 };
                left.Children.Add(new TextBlock { Text = (string.IsNullOrWhiteSpace(e.Site) ? "(未命名站点)" : e.Site) + " · " + (e.Username ?? ""), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                left.Children.Add(new TextBlock { Text = "验证码：" + code + "  (" + Totp.SecondsRemaining() + "s)", FontSize = 18, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") });
                Grid.SetColumn(left, 0);
                var copy = new Button { Content = "复制" };
                copy.Click += (_, _) => { var dp = new Windows.ApplicationModel.DataTransfer.DataPackage(); dp.SetText(code); Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp); };
                Grid.SetColumn(copy, 1);
                var del = new Button { Content = "停用" };
                del.Click += async (_, _) =>
                {
                    var ne = new VaultEntry { Id = e.Id, Site = e.Site, Username = e.Username, Password = e.Password, TotpSecret = "" };
                    PasswordVault.AddOrUpdate(ne);
                    RebuildTotp();
                };
                Grid.SetColumn(del, 2);
                row.Children.Add(left); row.Children.Add(copy); row.Children.Add(del);
                totpList.Children.Add(row);
            }
        }
        RebuildTotp();
        root.Children.Add(new TextBlock { Text = "已启用两步验证的条目", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(totpList);

        // 启用 TOTP：选择条目 + 输入密钥
        var enableRow = new StackPanel { Spacing = 6, Orientation = Orientation.Horizontal };
        var entryPicker = new ComboBox { Width = 220, PlaceholderText = "选择条目" };
        foreach (var e in entries) entryPicker.Items.Add((string.IsNullOrWhiteSpace(e.Site) ? "(未命名)" : e.Site) + " · " + (e.Username ?? ""));
        var secretBox = new TextBox { Width = 240, PlaceholderText = "Base32 共享密钥" };
        var enableBtn = new Button { Content = "启用" };
        enableBtn.Click += async (_, _) =>
        {
            int idx = entryPicker.SelectedIndex;
            if (idx < 0 || idx >= entries.Count) { await ShowMessageAsync("TOTP", "请先选择条目。"); return; }
            string sec = (secretBox.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(sec)) { await ShowMessageAsync("TOTP", "请填写 Base32 共享密钥。"); return; }
            var e = entries[idx];
            var ne = new VaultEntry { Id = e.Id, Site = e.Site, Username = e.Username, Password = e.Password, TotpSecret = sec };
            PasswordVault.AddOrUpdate(ne);
            entries = PasswordVault.GetEntries();
            entryPicker.Items.Clear();
            foreach (var x in entries) entryPicker.Items.Add((string.IsNullOrWhiteSpace(x.Site) ? "(未命名)" : x.Site) + " · " + (x.Username ?? ""));
            secretBox.Text = "";
            RebuildTotp();
            Status.Text = "已为 “" + (e.Site ?? "") + "” 启用两步验证。";
        };
        enableRow.Children.Add(entryPicker);
        enableRow.Children.Add(secretBox);
        enableRow.Children.Add(enableBtn);
        root.Children.Add(new TextBlock { Text = "为条目启用 TOTP", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(enableRow);

        // 安全审计
        var auditBtn = new Button { Content = "运行安全审计" };
        var auditResult = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
        auditBtn.Click += (_, _) =>
        {
            var all = PasswordVault.GetEntries();
            var weak = all.Where(x => string.IsNullOrEmpty(x.Password) || x.Password.Length < 8).ToList();
            var reused = all.GroupBy(x => x.Password).Where(g => g.Count() > 1 && !string.IsNullOrEmpty(g.Key)).Select(g => g.Key).ToList();
            var noUser = all.Where(x => string.IsNullOrWhiteSpace(x.Username)).ToList();
            var sb = new StringBuilder();
            sb.AppendLine("共 " + all.Count + " 条。");
            sb.AppendLine("弱密码（长度<8 或空）：" + weak.Count + (weak.Count > 0 ? "（" + string.Join("、", weak.Select(x => x.Site)) + "）" : "") + "。");
            sb.AppendLine("重复密码：" + reused.Count + (reused.Count > 0 ? "（" + string.Join("、", reused.Select(p => p.Length > 4 ? p.Substring(0, 4) + "…" : p)) + "）" : "") + "。");
            sb.AppendLine("未填用户名：" + noUser.Count + "。");
            if (weak.Count == 0 && reused.Count == 0 && noUser.Count == 0) sb.AppendLine("未发现常见风险。");
            auditResult.Text = sb.ToString();
        };
        root.Children.Add(auditBtn);
        root.Children.Add(auditResult);

        var dlg = new ContentDialog
        {
            XamlRoot = PageArea.XamlRoot,
            Title = "验证器（TOTP）与安全审计",
            Content = new ScrollViewer { Content = root, MaxHeight = 560, Width = 540 },
            CloseButtonText = "关闭"
        };
        await dlg.ShowAsync();
    }
}