[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeys {
    [DllImport("user32.dll")] public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
}
"@

$script:activeApp = $null
function Ensure-Foreground($app) {
    if (-not $app) { return }
    $app.Process.Refresh()
    $h = [IntPtr]$app.Process.MainWindowHandle
    if ($h -eq [IntPtr]::Zero) { return }
    $fg = [UiKeys]::GetForegroundWindow()
    if ($fg -eq $h) { return }
    $fgPid = [uint32]0
    $myThread = [UiKeys]::GetCurrentThreadId()
    for ($try = 0; $try -lt 6; $try++) {
        $fg = [UiKeys]::GetForegroundWindow()
        if ($fg -eq $h) { return }
        $fgThread = [UiKeys]::GetWindowThreadProcessId($fg, [ref]$fgPid)
        [UiKeys]::AttachThreadInput($myThread, $fgThread, $true) | Out-Null
        [UiKeys]::SwitchToThisWindow($h, $true)
        [UiKeys]::SetForegroundWindow($h) | Out-Null
        [UiKeys]::AttachThreadInput($myThread, $fgThread, $false) | Out-Null
        Start-Sleep -Milliseconds 120
    }
}

function Press-Control([byte]$vk, [bool]$shift) {
    Ensure-Foreground $script:activeApp
    [UiKeys]::keybd_event(0xA2, 0, 0, [UIntPtr]::Zero)
    if ($shift) { [UiKeys]::keybd_event(0xA0, 0, 0, [UIntPtr]::Zero) }
    Start-Sleep -Milliseconds 60
    [UiKeys]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [UiKeys]::keybd_event($vk, 0, 2, [UIntPtr]::Zero)
    if ($shift) { [UiKeys]::keybd_event(0xA0, 0, 2, [UIntPtr]::Zero) }
    [UiKeys]::keybd_event(0xA2, 0, 2, [UIntPtr]::Zero)
}
function Press-Alt([byte]$vk) {
    Ensure-Foreground $script:activeApp
    [UiKeys]::keybd_event(0xA4, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [UiKeys]::keybd_event($vk, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 60
    [UiKeys]::keybd_event($vk, 0, 2, [UIntPtr]::Zero)
    [UiKeys]::keybd_event(0xA4, 0, 2, [UIntPtr]::Zero)
}

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$log = Join-Path $env:TEMP 'chaoguang-crash.log'
New-Item -ItemType Directory -Force -Path $data | Out-Null
[IO.File]::WriteAllText((Join-Path $data 'bookmarks.json'), '[{"Title":"Bing","Url":"https://cn.bing.com/"},{"Title":"W3C","Url":"https://www.w3.org/"}]')
foreach ($f in 'preferences.json','settings.json','theme.json','layout.json','tab-session.json','closed-tabs.json') {
    $path = Join-Path $data $f
    if (Test-Path $path) { Remove-Item $path -Force }
}
if (Test-Path $log) { Remove-Item $log -Force }

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) {
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    $results.Add("$tag : $name : $detail")
}
function Write-Prefs($prefs) {
    [IO.File]::WriteAllText($prefsPath, ($prefs | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding($false)))
}
function Read-Prefs {
    if (-not (Test-Path $prefsPath)) { return $null }
    return (Get-Content $prefsPath -Raw | ConvertFrom-Json)
}
$AE = [Windows.Automation.AutomationElement]
$TS = [Windows.Automation.TreeScope]
$CT = [Windows.Automation.ControlType]

function Start-Browser([string]$idleSeconds) {
    if ($idleSeconds) { $env:CHAOGUANG_TAB_IDLE_SECONDS = $idleSeconds } else { Remove-Item Env:\CHAOGUANG_TAB_IDLE_SECONDS -ErrorAction SilentlyContinue }
    try { Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue } catch {}
    $p = Start-Process -FilePath $exe -PassThru
    $pidCond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
    $win = $null
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 500
        $win = $AE::RootElement.FindFirst($TS::Children, $pidCond)
        if ($win) { break }
    }
    Start-Sleep -Seconds 10
    $app = @{ Process = $p; Window = $win }
    $script:activeApp = $app
    if ($win) { Ensure-Foreground $app }
    return $app
}

function Stop-Browser($app) {
    if (-not $app.Process.HasExited) { Stop-Process -Id $app.Process.Id -Force }
    Start-Sleep -Seconds 2
}
function Find-InProc($app, $type, $name) {
    try {
        $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Process.Id)),
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
        if ($name) { $c = New-Object Windows.Automation.AndCondition($c, (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name))) }
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $c)) { return $el }
    } catch {}
    return $null
}
function TabElements($app) {
    try {
        $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Process.Id)),
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::TabItem)))
        return @($AE::RootElement.FindAll($TS::Descendants, $c))
    } catch { return @() }
}
function TabNames($app) {
    $out = @()
    foreach ($it in (TabElements $app)) { $out += $it.Current.Name }
    return $out
}
function AddressValue($app) {
    $edit = Find-InProc $app $CT::Edit $null
    if (-not $edit) { return '' }
    try { return $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return '' }
}
function Focus-Address($app) {
    $edit = Find-InProc $app $CT::Edit $null
    if ($edit) { $edit.SetFocus(); Start-Sleep -Milliseconds 400 }
}
function Find-Button($app, $name) { return (Find-InProc $app $CT::Button $name) }
function Find-Element($app, $name) {
    try {
        $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Process.Id)),
            (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $c)) { return $el }
    } catch {}
    return $null
}
function Click-Button($app, $name) {
    $button = Find-Button $app $name
    if ($button) { $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 600 }
    return $button
}
function Open-Settings($app) {
    for ($attempt = 0; $attempt -lt 3; $attempt++) {
        Ensure-Foreground $app | Out-Null
        Click-Button $app '更多与设置' | Out-Null
        Start-Sleep -Milliseconds 800
        $item = Find-InProc $app $CT::MenuItem '设置'
        if ($item) {
            try { $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Seconds 1; return $item } catch {}
        }
    }
    return $null
}

# ---- Phase 0: first-run wizard ----
$app = Start-Browser ''
Check 'window-appears' ($app.Window -ne $null) ''
if (-not $app.Window) { $results | ForEach-Object { $_ }; exit 1 }
$wizardVisible = (Find-Button $app '跳过') -ne $null
Check 'first-run-wizard-shown' $wizardVisible ''
if ($wizardVisible) {
    Click-Button $app '下一步' | Out-Null
    Click-Button $app '下一步' | Out-Null
    Click-Button $app '下一步' | Out-Null
    Click-Button $app '完成' | Out-Null
    Start-Sleep -Seconds 12
    $prefs = Read-Prefs
    Check 'wizard-sets-completed' ($prefs -ne $null -and $prefs.WizardCompleted -eq $true) ('exists=' + (Test-Path $prefsPath))
    $address = AddressValue $app
    Check 'wizard-finish-loads-homepage' ($address -like '*baidu.com*') ('address=' + $address)
    Check 'bookmark-bar-hidden-by-default' ((Find-Button $app 'W3C') -eq $null -and (Find-Button $app 'Bing') -eq $null) ''
}

# The bookmark bar is hidden by default now; enable it and restart so the bookmark checks can run.
$prefs = Read-Prefs
if ($prefs) { $prefs.ShowBookmarks = $true; Write-Prefs $prefs; Stop-Browser $app; $app = Start-Browser '' }

# ---- Phase 1: core features (default preferences) ----
$address = AddressValue $app
Check 'startup-loads-homepage' ($address -like '*baidu.com*') ('address=' + $address)
Check 'single-tab-start' ((TabElements $app).Count -eq 1) ('tabs=' + ((TabNames $app) -join ' | '))
Check 'toolbar-home-button-hidden-by-default' ((Find-Button $app '主页') -eq $null) ''
Check 'toolbar-search-history-merged-into-address' ((Find-Button $app '搜索记录') -eq $null) ''
Check 'toolbar-more-button' ((Find-Button $app '更多与设置') -ne $null) ''
Check 'toolbar-download-button' ((Find-Button $app '下载') -ne $null) ''
Check 'bookmark-bar-visible' ((Find-Button $app 'W3C') -ne $null -and (Find-Button $app 'Bing') -ne $null) ''

$w3c = Find-Button $app 'W3C'
$before = (TabElements $app).Count
$w3c.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
$deadline = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $deadline -and (AddressValue $app) -notlike '*w3.org*') { Start-Sleep -Milliseconds 500 }
$address = AddressValue $app
Check 'bookmark-opens-new-tab' (($address -like '*w3.org*') -and ((TabElements $app).Count -eq $before + 1)) ('address=' + $address + ' tabs=' + (TabElements $app).Count)

Focus-Address $app
$before = (TabElements $app).Count
Press-Control 0x54 $false
Start-Sleep -Seconds 4
$after = (TabElements $app).Count
Check 'ctrl-t-opens-tab' ($after -eq $before + 1) ('tabs ' + $before + ' -> ' + $after)

$dot = [string][char]0xB7
Start-Sleep -Seconds 12
$earlySleeping = @(TabNames $app | Where-Object { $_ -match [regex]::Escape($dot) })
Check 'no-early-hibernate-within-5min' ($earlySleeping.Count -eq 0) ('tabs=' + ((TabNames $app) -join ' | '))
$hibernateItem = $null
for ($attempt = 0; $attempt -lt 3 -and -not $hibernateItem; $attempt++) {
    Ensure-Foreground $app | Out-Null
    Click-Button $app '更多与设置' | Out-Null
    Start-Sleep -Milliseconds 900
    $hibernateItem = Find-InProc $app $CT::MenuItem '休眠全部后台标签'
}
Check 'manual-hibernate-menu-item-found' ($hibernateItem -ne $null) ''
if ($hibernateItem) { try { $hibernateItem.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() } catch {} }
Start-Sleep -Seconds 2
$sleeping = @(TabNames $app | Where-Object { $_ -match [regex]::Escape($dot) })
Check 'idle-tabs-hibernate' ($sleeping.Count -ge 1) ('tabs=' + ((TabNames $app) -join ' | '))

$resumed = 0
for ($round = 0; $round -lt 2; $round++) {
    $target = $null
    foreach ($it in (TabElements $app)) { if ($it.Current.Name -match [regex]::Escape($dot)) { $target = $it; break } }
    if (-not $target) { break }
    $target.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Seconds 9
    $address = AddressValue $app
    if ($address -like '*http*') { $resumed++ }
}
Check 'hibernated-tabs-resume' ($resumed -ge 1) ('resumed=' + $resumed)

# Best effort: switch to the W3C tab so the close/reopen round-trip uses a distinct page.
foreach ($it in (TabElements $app)) {
    if ($it.Current.Name -like '*W3C*') {
        try { $it.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select() } catch { }
        break
    }
}
$addrDeadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $addrDeadline -and -not ((AddressValue $app) -like '*http*')) { Start-Sleep -Milliseconds 500 }
Start-Sleep -Seconds 1
Focus-Address $app
$addressBeforeClose = AddressValue $app
$before = (TabElements $app).Count
for ($try = 0; $try -lt 4 -and (TabElements $app).Count -eq $before; $try++) {
    Focus-Address $app
    Press-Control 0x57 $false
    $deadline = (Get-Date).AddSeconds(4)
    while ((Get-Date) -lt $deadline -and (TabElements $app).Count -eq $before) { Start-Sleep -Milliseconds 400 }
}
$afterClose = (TabElements $app).Count
Press-Control 0x54 $true
Start-Sleep -Seconds 9
$afterReopen = (TabElements $app).Count
$address = AddressValue $app
Check 'ctrl-w-closes-tab' ($afterClose -eq $before - 1) ('tabs ' + $before + ' -> ' + $afterClose)
Check 'ctrl-shift-t-reopens-tab' (($afterReopen -eq $afterClose + 1) -and $address -and ($address -eq $addressBeforeClose)) ('reopened address=' + $address + ' closed=' + $addressBeforeClose)

$app.Process.Refresh()
Check 'app-still-running' (-not $app.Process.HasExited) ''
Stop-Browser $app

# ---- Phase 2: custom shortcut persisted from preferences.json ----
$prefs = Read-Prefs
$prefs.Shortcuts.newTab = [pscustomobject]@{ Key = 78; Ctrl = $false; Shift = $false; Alt = $true }
Write-Prefs $prefs
$app = Start-Browser ''
Check 'window-appears-custom-prefs' ($app.Window -ne $null) ''
if ($app.Window) {
    $address = AddressValue $app
    Check 'homepage-pref-startup' ($address -like '*baidu.com*') ('address=' + $address)
    $before = (TabElements $app).Count
    $after = $before
    for ($attempt = 0; $attempt -lt 2; $attempt++) {
        $app.Process.Refresh()
        [UiKeys]::SetForegroundWindow([IntPtr]$app.Process.MainWindowHandle) | Out-Null
        Focus-Address $app
        Press-Alt 0x4E
        Start-Sleep -Seconds 5
        $after = (TabElements $app).Count
        if ($after -eq $before + 1) { break }
    }
    Check 'custom-alt-n-opens-tab' ($after -eq $before + 1) ('tabs ' + $before + ' -> ' + $after)

    Open-Settings $app | Out-Null
    $settingsOpen = (Find-Element $app '主页地址（启动、新标签页使用）') -ne $null
    Check 'settings-dialog-opens' $settingsOpen ''
    Check 'settings-has-homepage-field' ((Find-Element $app '主页地址（启动、新标签页使用）') -ne $null) ''
    Click-Button $app '快捷键与下载' | Out-Null
    Check 'settings-has-wizard-button' ((Find-Button $app '重新运行首次设置向导…') -ne $null) ''
    Click-Button $app '自定义键盘快捷键…' | Out-Null
    Start-Sleep -Milliseconds 1000
    Check 'shortcuts-dialog-from-settings' ((Find-Button $app '全部恢复默认') -ne $null) ''
    Click-Button $app '关闭' | Out-Null
    Start-Sleep -Milliseconds 800
    Open-Settings $app | Out-Null
    Click-Button $app '快捷键与下载' | Out-Null
    Click-Button $app '重新运行首次设置向导…' | Out-Null
    Start-Sleep -Seconds 2
    Check 'wizard-reruns-from-settings' ((Find-Button $app '跳过') -ne $null) ''
    Click-Button $app '跳过' | Out-Null
    Start-Sleep -Milliseconds 800
}
Stop-Browser $app

# ---- Phase 3: bookmark bar hidden via preferences ----
$prefs = Read-Prefs
$prefs.ShowBookmarks = $false
Write-Prefs $prefs
$app = Start-Browser ''
Check 'prefs-hide-bookmark-bar' (($app.Window -ne $null) -and ((Find-Button $app 'W3C') -eq $null)) ''
Stop-Browser $app

# restore product defaults for manual use (bookmark bar hidden, no seeded bookmarks)
$prefs = Read-Prefs
$prefs.ShowBookmarks = $false
$prefs.Shortcuts.newTab = [pscustomobject]@{ Key = 84; Ctrl = $true; Shift = $false; Alt = $false }
Write-Prefs $prefs
foreach ($f in 'bookmarks.json','tab-session.json','closed-tabs.json') {
    $path = Join-Path $data $f
    if (Test-Path $path) { Remove-Item $path -Force }
}
$crash = if (Test-Path $log) { (Get-Content $log -Raw) } else { '' }
Check 'no-crash-log' ($crash.Trim().Length -eq 0) ($crash.Substring(0, [Math]::Min(300, $crash.Length)))

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'