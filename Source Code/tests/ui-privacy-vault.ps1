[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeysP {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Edge18.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
New-Item -ItemType Directory -Force -Path $data | Out-Null
$vaultDir = Join-Path $data 'password-vault'
if (Test-Path $vaultDir) { Remove-Item $vaultDir -Recurse -Force -ErrorAction SilentlyContinue }
foreach ($f in 'bookmarks.json','history.json','search-history.json','tab-session.json','closed-tabs.json','running.lock') { $p = Join-Path $data $f; if (Test-Path $p) { Remove-Item $p -Force } }
foreach ($x in 'WebView2','Extensions') { $p = Join-Path $data $x; if (Test-Path $p) { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue } }
$seed = @{ Homepage = 'https://www.baidu.com/'; SearchUrl = 'https://www.baidu.com/s?wd='; Theme = 0; ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $false; FontSize = 1; AdBlockEnabled = $true; CookiePolicy = 'none'; ErrorReportUpload = $true; HelloForVault = $true; StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true; PinnedExtensions = @(); Shortcuts = @{}; AskDownloadLocation = $true; DownloadFolder = ''; UpdateSource = 'github'; UpdateFrequency = 'never' }
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
function App-Windows($procId) { try { $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId); return $AE::RootElement.FindAll($TS::Children, $cond) } catch { return @() } }
function Find-InApp($procId, $name, $type) {
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)), (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name))); $hit = $w.FindFirst($TS::Descendants, $c); if ($hit) { return $hit } } catch {}
    }
    return $null
}
function Find-Prefix($procId, $prefix, $type) {
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type); foreach ($el in $w.FindAll($TS::Descendants, $c)) { try { if ($el.Current.Name -like ($prefix + '*')) { return $el } } catch {} } } catch {}
    }
    return $null
}
function Invoke-El($el) { if ($el) { try { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch {} } }
function Find-Any($procId, $name) {
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name); $hit = $w.FindFirst($TS::Descendants, $c); if ($hit) { return $hit } } catch {}
    }
    return $null
}
function Click-Button($procId, $name) { $b = Find-InApp $procId $name $CT::Button; Invoke-El $b; return $b }
function Wait-Name($procId, $name, $type, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) { $el = Find-InApp $procId $name $type; if ($el) { return $el }; Start-Sleep -Milliseconds 500 }
    return $null
}

$p = Start-Process -FilePath $exe -PassThru
$cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $null
for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, $cond) } catch {}; if ($win) { break } }
Start-Sleep -Seconds 9
if ($win) { try { $p.Refresh(); [UiKeysP]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null } catch {} }
Check 'window-appears' ($win -ne $null) ''

try {
    Check 'site-info-indicator' ((Find-InApp $p.Id '站点信息' $CT::Button) -ne $null) ''

    Click-Button $p.Id '设置' | Out-Null
    Start-Sleep -Seconds 2
    Check 'settings-font-size' ((Find-InApp $p.Id '网页字体大小' $CT::ComboBox) -ne $null) ''
    Check 'settings-adblock-toggle' ((Find-Any $p.Id '广告 / 跟踪拦截（内置规则）') -ne $null) ''
    Check 'settings-blocked-ads-button' ((Find-InApp $p.Id '高级：你阻止的广告…' $CT::Button) -ne $null) ''
    Check 'settings-protection-report-button' ((Find-InApp $p.Id '查看保护报告' $CT::Button) -ne $null) ''
    Check 'settings-cookie-policy' ((Find-InApp $p.Id 'Cookie 设置' $CT::ComboBox) -ne $null) ''
    Check 'settings-web-inspector' ((Find-InApp $p.Id '打开 Web 检查器（开发者工具）' $CT::Button) -ne $null) ''
    Check 'settings-clear-browsing' ((Find-InApp $p.Id '清除浏览数据…' $CT::Button) -ne $null) ''
    Check 'settings-error-report-toggle' ((Find-Any $p.Id '自动上传错误报告到更新源 Issue') -ne $null) ''
    Check 'settings-password-manager-button' ((Find-InApp $p.Id '打开密码管理器…' $CT::Button) -ne $null) ''
    Check 'settings-hello-toggle' ((Find-Any $p.Id '查看密码时优先使用 Windows Hello') -ne $null) ''

    Click-Button $p.Id '打开密码管理器…' | Out-Null
    $setupTitle = $null
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) { $setupTitle = Find-InApp $p.Id '创建密码管理器' $CT::Text; if ($setupTitle) { break }; Start-Sleep -Milliseconds 500 }
    Check 'vault-first-run-dialog' ($setupTitle -ne $null) ''
    Check 'vault-set-password-field' ((Find-InApp $p.Id '设置主密码' $CT::Edit) -ne $null) ''
    try { [UiKeysP]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null; Start-Sleep -Milliseconds 400; [System.Windows.Forms.SendKeys]::SendWait('{ESC}') } catch {}
    Start-Sleep -Seconds 1
}
finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
    Start-Sleep -Seconds 2
    Get-Process msedgewebview2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if (Test-Path $vaultDir) { Remove-Item $vaultDir -Recurse -Force -ErrorAction SilentlyContinue }
}

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'
