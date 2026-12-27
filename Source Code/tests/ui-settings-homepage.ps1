[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeys2 {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
New-Item -ItemType Directory -Force -Path $data | Out-Null
$seed = @{ Homepage = 'https://cn.bing.com/'; SearchUrl = 'https://cn.bing.com/search?q='; Theme = 0; ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $true; StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true; Shortcuts = @{} }
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
foreach ($f in 'tab-session.json','closed-tabs.json') { $p = Join-Path $data $f; if (Test-Path $p) { Remove-Item $p -Force } }

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
function Start-Browser {
    try { Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue } catch {}
    $p = Start-Process -FilePath $exe -PassThru
    $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
    $win = $null
    for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; $win = $AE::RootElement.FindFirst($TS::Children, $cond); if ($win) { break } }
    Start-Sleep -Seconds 10
    if ($win) { $p.Refresh(); [UiKeys2]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null }
    return @{ Process = $p; Window = $win }
}
function Stop-Browser($app) { if (-not $app.Process.HasExited) { Stop-Process -Id $app.Process.Id -Force }; Start-Sleep -Seconds 2 }
function Find-InProc($app, $type, $name) {
    try {
        $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Process.Id)),
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
        if ($name) { $c = New-Object Windows.Automation.AndCondition($c, (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name))) }
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $c)) { return $el }
    } catch {}
    return $null
}
function AddressValue($app) {
    $edit = Find-InProc $app $CT::Edit $null
    if (-not $edit) { return '' }
    try { return $edit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch { return '' }
}
function Find-Button($app, $name) { return (Find-InProc $app $CT::Button $name) }
function Click-Button($app, $name) { $b = Find-Button $app $name; if ($b) { $b.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 700 }; return $b }
function Open-Settings($app) {
    Click-Button $app '更多与设置' | Out-Null
    Start-Sleep -Milliseconds 600
    $item = Find-InProc $app $CT::MenuItem '设置'
    if ($item) { $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Seconds 1 }
    return $item
}

$app = Start-Browser
Check 'window-appears' ($app.Window -ne $null) ''
if ($app.Window) {
    Open-Settings $app | Out-Null
    Check 'settings-opens' ((Find-Button $app '保存主页') -ne $null) ''

    $edits = @($AE::RootElement.FindAll($TS::Descendants, (New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Process.Id)), (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Edit))))))
    $homeEdit = $null
    foreach ($e in $edits) { if ($e.Current.Name -like '主页地址*') { $homeEdit = $e; break } }
    if (-not $homeEdit) { foreach ($e in $edits) { if (($e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value) -eq 'https://cn.bing.com/') { $homeEdit = $e; break } } }
    Check 'homepage-field-found' ($homeEdit -ne $null) ''

    if ($homeEdit) {
        $homeEdit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('example.com')
        Start-Sleep -Milliseconds 400
        Click-Button $app '保存主页' | Out-Null
        Start-Sleep -Seconds 2
        $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
        Check 'homepage-normalized' ($prefs.Homepage.TrimEnd('/') -eq 'https://example.com') ('homepage=' + $prefs.Homepage)

        $homeEdit.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('not a url')
        Start-Sleep -Milliseconds 400
        Click-Button $app '保存主页' | Out-Null
        Start-Sleep -Seconds 1
        $prefs = Get-Content $prefsPath -Raw | ConvertFrom-Json
        Check 'invalid-homepage-rejected' ($prefs.Homepage.TrimEnd('/') -eq 'https://example.com') ('homepage=' + $prefs.Homepage)
    }
    Click-Button $app '关闭' | Out-Null
}
Stop-Browser $app

# persist across restart
$app = Start-Browser
Check 'homepage-persists-across-restart' ((AddressValue $app) -like '*example.com*') ('address=' + (AddressValue $app))
Stop-Browser $app

$seed.Homepage = 'https://cn.bing.com/'
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'