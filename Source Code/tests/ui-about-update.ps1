[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeys6 {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Edge18.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$logPath = Join-Path $data ('logs\' + (Get-Date -Format yyyyMMdd) + '.log')
New-Item -ItemType Directory -Force -Path $data | Out-Null
foreach ($f in 'bookmarks.json','history.json','search-history.json','tab-session.json','closed-tabs.json','running.lock') { $p = Join-Path $data $f; if (Test-Path $p) { Remove-Item $p -Force } }
foreach ($x in 'WebView2','Extensions') { $p = Join-Path $data $x; if (Test-Path $p) { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue } }
$seed = @{ Homepage = 'https://www.baidu.com/'; SearchUrl = 'https://www.baidu.com/s?wd='; Theme = 0; ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $false; StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true; PinnedExtensions = @(); Shortcuts = @{}; AskDownloadLocation = $true; DownloadFolder = ''; UpdateSource = 'github'; UpdateFrequency = 'never' }
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
if (Test-Path $logPath) { Remove-Item $logPath -Force }

# local fake update feed + package
$feedPath = Join-Path $env:TEMP 'chaoguang-update-feed.json'
$pkgPath = Join-Path $env:TEMP 'chaoguang-update-pkg.exe'
[IO.File]::WriteAllBytes($pkgPath, [byte[]](77,90,0,0,116,101,115,116))
$pkgUrl = 'file:///' + ($pkgPath -replace '\\','/')
$feedJson = '{"version":"1.0.1","url":"' + $pkgUrl + '","notes":"测试版本更新"}'
[IO.File]::WriteAllText($feedPath, $feedJson, (New-Object Text.UTF8Encoding($false)))
$env:CHAOGUANG_UPDATE_FEED = 'file:///' + ($feedPath -replace '\\','/')
$env:CHAOGUANG_UPDATE_COUNTDOWN = '3'
$env:CHAOGUANG_UPDATE_NOINSTALL = '1'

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
function Click-Button($procId, $name) { $b = Find-InApp $procId $name $CT::Button; Invoke-El $b; return $b }
function Wait-Name($procId, $name, $type, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) { $el = Find-InApp $procId $name $type; if ($el) { return $el }; Start-Sleep -Milliseconds 500 }
    return $null
}
function Wait-Prefix($procId, $prefix, $type, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) { $el = Find-Prefix $procId $prefix $type; if ($el) { return $el }; Start-Sleep -Milliseconds 500 }
    return $null
}

$p = Start-Process -FilePath $exe -PassThru
$cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $null
for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, $cond) } catch {}; if ($win) { break } }
Start-Sleep -Seconds 10
if ($win) { try { $p.Refresh(); [UiKeys6]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null } catch {} }
Check 'window-appears' ($win -ne $null) ''

try {
    Click-Button $p.Id '设置' | Out-Null
    Start-Sleep -Seconds 2
    Check 'settings-export-button' ((Find-InApp $p.Id '导出配置…' $CT::Button) -ne $null) ''
    Check 'settings-update-source' ((Find-InApp $p.Id '更新源' $CT::ComboBox) -ne $null) ''
    Check 'settings-update-frequency' ((Find-InApp $p.Id '自动检查更新' $CT::ComboBox) -ne $null) ''
    Check 'settings-check-update-button' ((Find-InApp $p.Id '立即检查更新' $CT::Button) -ne $null) ''
    Check 'settings-choose-download-folder' ((Find-InApp $p.Id '选择默认下载文件夹…' $CT::Button) -ne $null) ''
    Click-Button $p.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1

    Click-Button $p.Id '更多' | Out-Null
    Start-Sleep -Milliseconds 800
    $about = $null
    foreach ($w in (App-Windows $p.Id)) { try { $c = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, '关于我们'); $about = $w.FindFirst($TS::Descendants, $c); if ($about) { break } } catch {} }
    Invoke-El $about
    Start-Sleep -Seconds 2
    Check 'about-dialog-version' ((Find-Prefix $p.Id 'Chaoguang High-speed Browser' $CT::Text) -ne $null) ''
    Check 'about-dialog-copyright' ((Find-InApp $p.Id 'Copyright © Linwang' $CT::Text) -ne $null) ''
    Check 'about-dialog-ai-note' ((Find-InApp $p.Id '本项目部分使用 AI 辅助开发。' $CT::Text) -ne $null) ''
    Click-Button $p.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1

    Click-Button $p.Id '设置' | Out-Null
    Start-Sleep -Seconds 2
    Click-Button $p.Id '立即检查更新' | Out-Null
    $prompt = Wait-Prefix $p.Id '您有更新的版本 v1.0.1' $CT::Text 20
    Check 'update-prompt-shown' ($prompt -ne $null) ''
    $updateBtn = Wait-Name $p.Id '更新' $CT::Button 5
    Invoke-El $updateBtn
    $ready = Wait-Prefix $p.Id '您已下载更新包' $CT::Text 20
    Check 'update-countdown-shown' ($ready -ne $null) ''
    Start-Sleep -Seconds 6
    $logText = if (Test-Path $logPath) { Get-Content $logPath -Raw -Encoding UTF8 } else { '' }
    Check 'update-download-logged' ($logText -match '更新包下载完成') ''
    $updatesDir = Join-Path $data 'Updates'
    Check 'update-package-saved' ((Test-Path $updatesDir) -and @(Get-ChildItem $updatesDir -Filter 'chaoguang-1.0.1*' -ErrorAction SilentlyContinue).Count -ge 1) ''
}
finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
    Start-Sleep -Seconds 2
    Get-Process msedgewebview2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-Item $feedPath,$pkgPath -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $data 'Updates') -Recurse -Force -ErrorAction SilentlyContinue
}

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'
