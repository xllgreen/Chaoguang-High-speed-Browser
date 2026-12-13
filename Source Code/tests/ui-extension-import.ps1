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
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Edge18.Desktop.exe'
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

function App-Windows($procId) { try { $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId); return $AE::RootElement.FindAll($TS::Children, $cond) } catch { return @() } }
function Find-InApp($procId, $name, $type) {
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)), (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name))); $hit = $w.FindFirst($TS::Descendants, $c); if ($hit) { return $hit } } catch {}
    }
    return $null
}
function Find-InAppPrefix($procId, $namePrefix, $type) {
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type); foreach ($el in $w.FindAll($TS::Descendants, $c)) { try { if ($el.Current.Name -like ($namePrefix + '*')) { return $el } } catch {} } } catch {}
    }
    return $null
}
function Find-Picker($procId) {
    foreach ($w in (App-Windows $procId)) {
        try { $cc = New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty, '#32770'); $d = $w.FindFirst($TS::Descendants, $cc); if ($d) { return $d } } catch {}
    }
    return $null
}
function Invoke-El($el) { if ($el) { try { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch {} } }
function Click-Button($procId, $name) { $b = Find-InApp $procId $name $CT::Button; Invoke-El $b; return $b }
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
function AddressValue($app) { try { $cond = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Edit); $edit = $app.Window.FindFirst($TS::Descendants, $cond); if (-not $edit) { return '' }; return $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return '' } }

# ---- Phase 1: install CRX, pin to toolbar, verify persistence ----
$app = Start-App
Check 'window-appears' ($app.Window -ne $null) ''
Check 'web-page-accessible' ((AddressValue $app) -like '*bing.com*') ('address=' + (AddressValue $app))
if ($app.Window) {
    $more = Find-InApp $app.Process.Id '更多' $CT::Button; Invoke-El $more; Start-Sleep -Milliseconds 800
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
    Start-Sleep -Seconds 4

    Check 'install-succeeds' ((Find-InApp $app.Process.Id '扩展已安装' $CT::Text) -ne $null) ''
    Click-Button $app.Process.Id '确定' | Out-Null
    Start-Sleep -Milliseconds 800

    $manifests = @(Get-ChildItem -Path $extRoot -Recurse -Filter 'manifest.json' -ErrorAction SilentlyContinue)
    Check 'extension-files-extracted' ($manifests.Count -ge 1) ('manifests=' + $manifests.Count)

    # open the resident Extensions panel from toolbar
    $extBtn = Find-InApp $app.Process.Id '扩展' $CT::Button
    Invoke-El $extBtn
    Start-Sleep -Seconds 2
    Check 'extensions-panel-lists-extension' ((Find-InAppPrefix $app.Process.Id 'Chaoguang Test Extension' $CT::Text) -ne $null) ''

    # pin it
    $pin = Find-InApp $app.Process.Id '固定到工具栏' $CT::Button
    Check 'pin-control-present' ($pin -ne $null) ''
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
    Check 'record-has-newtab-page' (@($prefs.ExtensionRecords).Count -ge 1 -and @($prefs.ExtensionRecords)[0].NewTabPage -eq 'newtab.html') ('page=' + @($prefs.ExtensionRecords)[0].NewTabPage)

    # set extension page as new tab
    $extBtn = Find-InApp $app.Process.Id '扩展' $CT::Button
    Invoke-El $extBtn
    Start-Sleep -Seconds 2
    $useNewTab = Find-InApp $app.Process.Id '设为新标签页' $CT::Button
    Check 'newtab-control-present' ($useNewTab -ne $null) ''
    Invoke-El $useNewTab
    Start-Sleep -Seconds 1
    $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
    Check 'newtab-mode-set-to-extension' ($prefs.NewTabMode -eq 'extension') ('mode=' + $prefs.NewTabMode)
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1

    $addrEdit = Find-InApp $app.Process.Id '输入网址或搜索词（Ctrl+L）' $CT::Edit
    if (-not $addrEdit) { $addrEdit = Find-InAppPrefix $app.Process.Id '' $CT::Edit }
    if ($addrEdit) { try { $addrEdit.SetFocus() } catch {} }
    Start-Sleep -Milliseconds 400
    Press-CtrlKey 0x54
    Start-Sleep -Seconds 4
    $address = AddressValue $app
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
    $extBtn = Find-InApp $app.Process.Id '扩展' $CT::Button
    Invoke-El $extBtn
    Start-Sleep -Seconds 2
    Check 'extension-after-restart' ((Find-InAppPrefix $app.Process.Id 'Chaoguang Test Extension' $CT::Text) -ne $null) ''
    Check 'newtab-setting-restored' ((Find-InApp $app.Process.Id '新标签页：使用中' $CT::Button) -ne $null) ''
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1

    $addrEdit = Find-InApp $app.Process.Id '输入网址或搜索词（Ctrl+L）' $CT::Edit
    if (-not $addrEdit) { $addrEdit = Find-InAppPrefix $app.Process.Id '' $CT::Edit }
    if ($addrEdit) { try { $addrEdit.SetFocus() } catch {} }
    Start-Sleep -Milliseconds 400
    Press-CtrlKey 0x54
    Start-Sleep -Seconds 4
    $address = AddressValue $app
    Check 'newtab-extension-after-restart' ($address -like '*chrome-extension://*') ('address=' + $address)

    # cleanup: two-step remove
    $extBtn = Find-InApp $app.Process.Id '扩展' $CT::Button
    Invoke-El $extBtn
    Start-Sleep -Seconds 2
    $remove = Find-InApp $app.Process.Id '移除' $CT::Button
    Invoke-El $remove
    Start-Sleep -Milliseconds 500
    $confirmRemove = Find-InApp $app.Process.Id '确认移除' $CT::Button
    Invoke-El $confirmRemove
    Start-Sleep -Seconds 2
    Click-Button $app.Process.Id '关闭' | Out-Null
    Start-Sleep -Seconds 1
    $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
    Check 'remove-restores-homepage-newtab' ($prefs.NewTabMode -eq 'homepage' -and @($prefs.ExtensionRecords).Count -eq 0) ('mode=' + $prefs.NewTabMode + ' records=' + @($prefs.ExtensionRecords).Count)
}
Stop-App $app
Remove-Item $extRoot -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'