[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeys5 {
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@
function Press-Key([byte]$vk) {
    [UiKeys5]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [UiKeys5]::keybd_event($vk, 0, 2, [UIntPtr]::Zero)
}

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Edge18.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$searchPath = Join-Path $data 'search-history.json'
New-Item -ItemType Directory -Force -Path $data | Out-Null
foreach ($f in 'bookmarks.json','history.json','search-history.json','tab-session.json','closed-tabs.json') {
    $p = Join-Path $data $f
    if (Test-Path $p) { Remove-Item $p -Force }
}
$seed = @{ Homepage = 'https://www.baidu.com/'; SearchUrl = 'https://www.baidu.com/s?wd='; Theme = 0; ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $false; StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true; PinnedExtensions = @(); Shortcuts = @{} }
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
function Invoke-El($el) { if ($el) { try { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch {} } }
function Click-Button($procId, $name) { $b = Find-InApp $procId $name $CT::Button; Invoke-El $b; return $b }
function AddressEdit($procId) {
    $e = Find-InApp $procId '输入网址或搜索词（Ctrl+L）' $CT::Edit
    if ($e) { return $e }
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Edit); $hit = $w.FindFirst($TS::Descendants, $c); if ($hit) { return $hit } } catch {}
    }
    return $null
}
function AddressValue($procId) { $e = AddressEdit $procId; if (-not $e) { return '' }; try { return $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return '' } }
function Wait-Address($procId, $like, $seconds) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline -and -not ((AddressValue $procId) -like $like)) { Start-Sleep -Milliseconds 500 }
    return (AddressValue $procId)
}

try { Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue } catch {}
$p = Start-Process -FilePath $exe -PassThru
$cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $null
for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, $cond) } catch {}; if ($win) { break } }
Start-Sleep -Seconds 10
if ($win) { try { $p.Refresh(); [UiKeys5]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null } catch {} }
Check 'window-appears' ($win -ne $null) ''

try {
    $address = Wait-Address $p.Id '*baidu.com*' 25
    Check 'startup-homepage' ($address -like '*baidu.com*') ('address=' + $address)

    $query = '晁光 搜索记录测试'
    $edit = AddressEdit $p.Id
    if ($edit) {
        $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($query)
        $edit.SetFocus()
        Start-Sleep -Milliseconds 400
        Press-Key 0x0D
    }
    $address = Wait-Address $p.Id '*baidu.com/s*' 20
    Check 'search-navigates' ($address -like '*baidu.com/s*') ('address=' + $address)

    $recorded = $false
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $deadline -and -not $recorded) {
        if (Test-Path $searchPath) {
            try { $list = Get-Content $searchPath -Raw | ConvertFrom-Json; if (@($list) -contains $query) { $recorded = $true } } catch {}
        }
        if (-not $recorded) { Start-Sleep -Milliseconds 500 }
    }
    Check 'search-recorded' $recorded ('file=' + (Test-Path $searchPath))

    Click-Button $p.Id '搜索记录' | Out-Null
    Start-Sleep -Seconds 1
    $entry = $null
    foreach ($w in (App-Windows $p.Id)) {
        try {
            $c = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $query)
            $entry = $w.FindFirst($TS::Descendants, $c)
            if ($entry) { break }
        } catch {}
    }
    Check 'search-history-menu-lists-query' ($entry -ne $null) ''

    foreach ($w in (App-Windows $p.Id)) {
        try {
            $c = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, '清除搜索记录')
            $clear = $w.FindFirst($TS::Descendants, $c)
            if ($clear) { $clear.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); break }
        } catch {}
    }
    Start-Sleep -Seconds 1
    $cleared = $false
    if (Test-Path $searchPath) { try { $list = Get-Content $searchPath -Raw | ConvertFrom-Json; if (@($list).Count -eq 0) { $cleared = $true } } catch { $cleared = $true } } else { $cleared = $true }
    Check 'search-history-cleared' $cleared ''

    Click-Button $p.Id '主页' | Out-Null
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline -and ((AddressValue $p.Id) -notmatch '^https?://(www\.)?baidu\.com/?$')) { Start-Sleep -Milliseconds 500 }
    $address = AddressValue $p.Id
    Check 'home-button-navigates-home' ($address -match '^https?://(www\.)?baidu\.com/?$') ('address=' + $address)

    Click-Button $p.Id '下载' | Out-Null
    $downloadDialog = $null
    $downloadDeadline = (Get-Date).AddSeconds(8)
    while ((Get-Date) -lt $downloadDeadline -and -not $downloadDialog) {
        $downloadDialog = Find-InApp $p.Id '下载中心' $CT::Text
        if (-not $downloadDialog) { $downloadDialog = Find-InApp $p.Id '关闭' $CT::Button }
        if (-not $downloadDialog) { Start-Sleep -Milliseconds 500 }
    }
    Check 'download-button-opens-center' ($downloadDialog -ne $null) ('dialog=' + ($downloadDialog -ne $null))
}
finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
    Start-Sleep -Seconds 2
    Get-Process msedgewebview2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $data 'search-history.json') -Force -ErrorAction SilentlyContinue
}

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'
