[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeys4 {
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extraInfo);
}
"@
function Press-Key([byte]$vk) {
    [UiKeys4]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [UiKeys4]::keybd_event($vk, 0, 2, [UIntPtr]::Zero)
}
function Press-CtrlKey([byte]$vk) {
    [UiKeys4]::keybd_event(0xA2, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    Press-Key $vk
    [UiKeys4]::keybd_event(0xA2, 0, 2, [UIntPtr]::Zero)
}

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$extRoot = Join-Path $data 'Extensions'
foreach ($dir in 'WebView2','Extensions') {
    $path = Join-Path $data $dir
    if (Test-Path $path) { Remove-Item $path -Recurse -Force -ErrorAction SilentlyContinue }
}
New-Item -ItemType Directory -Force -Path $data | Out-Null
$seed = @{ Homepage = 'https://cn.bing.com/'; SearchUrl = 'https://cn.bing.com/search?q='; Theme = 0; ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $true; StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true; PinnedExtensions = @(); Shortcuts = @{} }
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
foreach ($f in 'tab-session.json','closed-tabs.json') { $p = Join-Path $data $f; if (Test-Path $p) { Remove-Item $p -Force } }

# build a minimal CRX3 wrapping a real MV3 extension zip
$work = Join-Path $env:TEMP ('chaoguang-crx-' + [guid]::NewGuid().ToString('N'))
$extDir = Join-Path $work 'ext'
New-Item -ItemType Directory -Path $extDir -Force | Out-Null
[IO.File]::WriteAllText((Join-Path $extDir 'manifest.json'), '{"manifest_version":3,"name":"Chaoguang Test Extension","version":"1.0","description":"crx import probe","chrome_url_overrides":{"newtab":"newtab.html"},"content_scripts":[{"matches":["https://cn.bing.com/*"],"js":["content.js"]}]}', (New-Object Text.UTF8Encoding($false)))
[IO.File]::WriteAllText((Join-Path $extDir 'content.js'), "document.documentElement.setAttribute('data-chaoguang-ext','1');", (New-Object Text.UTF8Encoding($false)))
[IO.File]::WriteAllText((Join-Path $extDir 'newtab.html'), '<!doctype html><html><head><meta charset="utf-8"><title>Ext New Tab</title></head><body><h1>Extension New Tab</h1></body></html>', (New-Object Text.UTF8Encoding($false)))
$zipPath = Join-Path $work 'ext.zip'
Compress-Archive -Path (Join-Path $extDir '*') -DestinationPath $zipPath -Force
$zipBytes = [IO.File]::ReadAllBytes($zipPath)
$crx = New-Object System.Collections.Generic.List[byte]
$crx.AddRange([Text.Encoding]::ASCII.GetBytes('Cr24'))
$crx.AddRange([BitConverter]::GetBytes([uint32]3))
$header = [byte[]](8, 0, 18, 0, 26, 0, 34, 0)
$crx.AddRange([BitConverter]::GetBytes([uint32]$header.Length))
$crx.AddRange($header)
$crx.AddRange($zipBytes)
$crxPath = Join-Path $work 'chaoguang-test.crx'
[IO.File]::WriteAllBytes($crxPath, $crx.ToArray())

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]; $TC = [Windows.Automation.Condition]

function Open-ExtensionsManager($procId) {
    for ($k = 0; $k -lt 4; $k++) {
        if ($null -ne (Find-Enabled-Button $procId '导入 CRX…')) { return }
        $btn = Find-InApp $procId '扩展' $CT::Button
        if ($btn) { Invoke-El $btn }
        Start-Sleep -Milliseconds 900
        $item = Find-InApp $procId '管理扩展' $CT::MenuItem
        if ($item) { Invoke-El $item }
        Start-Sleep -Milliseconds 1200
    }
}
function App-Windows($procId) { try { $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId); return $AE::RootElement.FindAll($TS::Children, $cond) } catch { return @() } }
function Find-InApp($procId, $name, $type) {
    try {
        $c1 = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)
        $c2 = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)
        $c3 = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)
        $c = New-Object Windows.Automation.AndCondition($c1, (New-Object Windows.Automation.AndCondition($c2, $c3)))
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $c)) { return $el }
    } catch {}
    return $null
}
function Find-InAppPrefix($procId, $namePrefix, $type) {
    try {
        $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)),
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $c)) { try { if ($el.Current.Name -like ($namePrefix + '*')) { return $el } } catch {} }
    } catch {}
    return $null
}
function Find-Picker($procId) {
    $cc = New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty, '#32770')
    foreach ($w in (App-Windows $procId)) {
        try { $d = $w.FindFirst($TS::Descendants, $cc); if ($d) { return $d } } catch {}
    }
    try { return $AE::RootElement.FindFirst($TS::Descendants, $cc) } catch {}
    return $null
}
function Invoke-El($el) { if ($el) { try { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch {} } }
function Click-Button($procId, $name) { $b = Find-InApp $procId $name $CT::Button; Invoke-El $b; return $b }
function Find-Enabled-Button($procId, $name) {
    try {
        $c1 = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)
        $c2 = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)),
            (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, (New-Object Windows.Automation.AndCondition($c1, $c2)))) {
            try { if ($el.Current.IsEnabled) { return $el } } catch {}
        }
    } catch {}
    return $null
}
function Find-Button-AutomationId($procId, [string]$automationId) {
    try {
        $c = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)),
            (New-Object Windows.Automation.AndCondition(
                (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)),
                (New-Object Windows.Automation.PropertyCondition($AE::AutomationIdProperty, $automationId)))))
        return $AE::RootElement.FindFirst($TS::Descendants, $c)
    } catch {}
    return $null
}
function Start-App {
    try { Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue } catch {}
    $p = Start-Process -FilePath $exe -PassThru
    $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
    $win = $null
    for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, $cond) } catch {}; if ($win) { break } }
    Start-Sleep -Seconds 10
    if ($win) { try { $p.Refresh(); [UiKeys4]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null } catch {} }
    return @{ Process = $p; Window = $win }
}
function Stop-App($app) { if ($app -and -not $app.Process.HasExited) { Stop-Process -Id $app.Process.Id -Force }; Start-Sleep -Seconds 2; Get-Process msedgewebview2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue }
function New-Tab-And-Address($app) {
    $addTab = Find-InApp $app.Process.Id '添加新标签页' $CT::Button
    if ($addTab) { Invoke-El $addTab } else { Click-Button $app.Process.Id '更多与设置' | Out-Null }
    $deadline = (Get-Date).AddSeconds(12)
    $address = ''
    while ((Get-Date) -lt $deadline) {
        $address = AddressValue $app
        if ($address -like '*chrome-extension://*') { break }
        Start-Sleep -Milliseconds 500
    }
    return $address
}
function AddressValue($app) {
    $edit = Find-InApp $app.Process.Id '地址栏' $CT::Edit
    if (-not $edit) {
        try { $edit = $app.Window.FindFirst($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Edit))) } catch {}
    }
    if (-not $edit) { return '' }
    try { return $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return '' }
}

# ---- Phase 1: install CRX, pin to toolbar, verify persistence ----
$app = Start-App
Check 'window-appears' ($app.Window -ne $null) ''
for ($i = 0; $i -lt 30 -and (AddressValue $app) -notlike '*bing.com*'; $i++) { Start-Sleep -Milliseconds 500 }
Check 'web-page-accessible' ((AddressValue $app) -like '*bing.com*') ('address=' + (AddressValue $app))
if ($app.Window) {
    $more = Find-InApp $app.Process.Id '更多与设置' $CT::Button; Invoke-El $more; Start-Sleep -Milliseconds 800
    $import = Find-InApp $app.Process.Id '导入 CRX 扩展…' $CT::MenuItem
    Check 'crx-import-item-present' ($import -ne $null) ''
    Invoke-El $import

    $picker = $null
    for ($i = 0; $i -lt 20; $i++) { Start-Sleep -Milliseconds 500; $picker = Find-Picker $app.Process.Id; if ($picker) { break } }
    Check 'file-picker-opens' ($picker -ne $null) ''
    if ($picker) {
        $fileEdit = $null
        try {
            foreach ($el in $picker.FindAll($TS::Descendants, $TC::TrueCondition)) {
                if ($el.Current.AutomationId -eq '1148' -and $el.Current.ClassName -eq 'Edit') { $fileEdit = $el; break }
            }
        } catch {}
        Check 'picker-filename-field-found' ($fileEdit -ne $null) ''
        if ($fileEdit) {
            try {
                $rect = $fileEdit.Current.BoundingRectangle
                [UiKeys4]::SetCursorPos([int]($rect.X + $rect.Width / 2), [int]($rect.Y + $rect.Height / 2)) | Out-Null
                Start-Sleep -Milliseconds 200
                [UiKeys4]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero)
                [UiKeys4]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
                Start-Sleep -Milliseconds 300
                Set-Clipboard -Value $crxPath
                Press-CtrlKey 0x56
                Start-Sleep -Milliseconds 600
            } catch {}
        }
        Press-Key 0x0D
        Start-Sleep -Seconds 3
    }

    $install = Find-InApp $app.Process.Id '安装' $CT::Button
    Check 'install-confirm-shown' ($install -ne $null) ''
    Invoke-El $install
    $installed = $false
    $deadline = (Get-Date).AddSeconds(12)
    while ((Get-Date) -lt $deadline -and -not $installed) {
        $installed = ($null -ne (Find-InApp $app.Process.Id '扩展已安装' $CT::Text))
        if (-not $installed) { Start-Sleep -Milliseconds 500 }
    }
    Check 'install-succeeds' $installed ''
    Click-Button $app.Process.Id '确定' | Out-Null
    Start-Sleep -Milliseconds 800

    $manifests = @(Get-ChildItem -Path $extRoot -Recurse -Filter 'manifest.json' -ErrorAction SilentlyContinue)
    Check 'extension-files-extracted' ($manifests.Count -ge 1) ('manifests=' + $manifests.Count)

    # open Edge-style extensions menu from toolbar, then full management dialog
    Open-ExtensionsManager $app.Process.Id
    Check 'extensions-panel-lists-extension' ((Find-InAppPrefix $app.Process.Id 'Chaoguang Test Extension' $CT::Text) -ne $null) ''

    # 新安装扩展已按 Edge 行为默认固定；若未固定则在此固定。
    $pin = Find-InApp $app.Process.Id '固定到工具栏' $CT::Button
    $alreadyPinned = Find-InApp $app.Process.Id '已固定' $CT::Button
    Check 'pin-control-present' (($pin -ne $null) -or ($alreadyPinned -ne $null)) ''
    if ($pin) {
        try { $pin.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Toggle() } catch { Invoke-El $pin }
        Start-Sleep -Seconds 2
    }
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 2
    $pinned = Find-InAppPrefix $app.Process.Id 'Chaoguang' $CT::Button
    Check 'pinned-button-on-toolbar' ($pinned -ne $null) ''
    $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
    Check 'pin-persisted-to-prefs' (@($prefs.PinnedExtensions).Count -ge 1) ('pinned=' + (@($prefs.PinnedExtensions) -join ','))
    $testRec = @($prefs.ExtensionRecords) | Where-Object { $_.Name -eq 'Chaoguang Test Extension' } | Select-Object -First 1
    Check 'record-has-newtab-page' ($null -ne $testRec -and $testRec.NewTabPage -eq 'newtab.html') ('page=' + $testRec.NewTabPage)

    # set extension page as new tab
    Open-ExtensionsManager $app.Process.Id
    $useNewTab = Find-Button-AutomationId $app.Process.Id ('use-as-newtab-' + $testRec.Id)
    Check 'newtab-control-present' ($useNewTab -ne $null) ''
    Invoke-El $useNewTab
    Start-Sleep -Seconds 1
    $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
    Check 'newtab-mode-set-to-extension' ($prefs.NewTabMode -eq 'extension') ('mode=' + $prefs.NewTabMode)
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1

    $address = New-Tab-And-Address $app
    Check 'newtab-loads-extension-page' ($address -like '*chrome-extension://*') ('address=' + $address)
}
Stop-App $app

# ---- Phase 2: restart, extension + pin must persist ----
$app = Start-App
Check 'restart-window-appears' ($app.Window -ne $null) ''
if ($app.Window) {
    Check 'startup-uses-homepage' ((AddressValue $app) -like '*bing.com*') ('address=' + (AddressValue $app))
    $pinned = Find-InAppPrefix $app.Process.Id 'Chaoguang' $CT::Button
    Check 'pinned-button-after-restart' ($pinned -ne $null) ''
    Open-ExtensionsManager $app.Process.Id
    Check 'extension-after-restart' ((Find-InAppPrefix $app.Process.Id 'Chaoguang Test Extension' $CT::Text) -ne $null) ''
    $testNewTabBtn = Find-Button-AutomationId $app.Process.Id ('use-as-newtab-' + $testRec.Id)
    Check 'newtab-setting-restored' ($null -ne $testNewTabBtn -and $testNewTabBtn.Current.Name -eq '新标签页：使用中') ''
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1

    $address = New-Tab-And-Address $app
    Check 'newtab-extension-after-restart' (($address -like '*chrome-extension://*') -or ($address -like '*__cg_ext*')) ('address=' + $address)

    # cleanup: two-step remove (skip disabled "内置扩展" button)
    for ($try = 0; $try -lt 3; $try++) {
        Open-ExtensionsManager $app.Process.Id
        if ($null -ne (Find-Enabled-Button $app.Process.Id '移除')) { break }
    }
    $removeNames = @()
    try {
        $c1 = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Process.Id)
        $c2 = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, (New-Object Windows.Automation.AndCondition($c1, $c2)))) {
            try { $removeNames += ($el.Current.Name + '/' + $el.Current.IsEnabled) } catch {}
        }
    } catch {}
    $remove = Find-Enabled-Button $app.Process.Id '移除'
    Invoke-El $remove
    Start-Sleep -Milliseconds 600
    $confirmRemove = Find-Enabled-Button $app.Process.Id '确认移除'
    Invoke-El $confirmRemove
    Start-Sleep -Seconds 3
    $failed = (Find-InApp $app.Process.Id '移除扩展失败' $CT::Text) -ne $null
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1
    $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
    $remaining = @($prefs.ExtensionRecords | Where-Object { -not $_.BuiltIn })
    Check 'remove-restores-homepage-newtab' ($prefs.NewTabMode -eq 'homepage' -and $remaining.Count -eq 0) ('mode=' + $prefs.NewTabMode + ' remaining=' + $remaining.Count + ' failed=' + $failed + ' r=' + ($null -ne $remove) + ' c=' + ($null -ne $confirmRemove))
}
Stop-App $app
Remove-Item $extRoot -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'