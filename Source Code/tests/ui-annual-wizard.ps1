[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class AnnualUi {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
"@
[AnnualUi]::SetProcessDPIAware() | Out-Null

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$AE = [Windows.Automation.AutomationElement]
$TS = [Windows.Automation.TreeScope]
$CT = [Windows.Automation.ControlType]

function Snap([string]$name) {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $path = Join-Path $env:TEMP $name
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Output "SNAP $path"
}

function Find-Button($win, [string]$name) {
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)),
        (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
    return $win.FindFirst($TS::Descendants, $cond)
}

function Find-Combo($win, [string]$name) {
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::ComboBox)),
        (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
    return $win.FindFirst($TS::Descendants, $cond)
}

function Read-Prefs {
    if (-not (Test-Path $prefsPath)) { return $null }
    return (Get-Content $prefsPath -Raw | ConvertFrom-Json)
}

New-Item -ItemType Directory -Force -Path $data | Out-Null
$prefs = Read-Prefs
if ($null -eq $prefs) { $prefs = [PSCustomObject]@{ Homepage = 'https://www.baidu.com/' } }
$prefs.WizardCompleted = $false
$prefs.Language = 'zh-CN'
[IO.File]::WriteAllText($prefsPath, ($prefs | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding($false)))
try { Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue } catch {}

$p = Start-Process -FilePath $exe -PassThru
$win = $null
for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 400
    $p.Refresh()
    if ($p.MainWindowHandle -ne [IntPtr]::Zero) {
        [AnnualUi]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null
        $win = $AE::FromHandle($p.MainWindowHandle)
        break
    }
}
Write-Output "WINDOW $($p.MainWindowHandle) $($win.Current.Name)"

try {
    Start-Sleep -Milliseconds 1200
    Snap 'annual-01-intro.png'
    Start-Sleep -Milliseconds 1800
    Snap 'annual-02-language-zh.png'

    $lang = Find-Combo $win '界面语言'
    Write-Output "LANG_COMBO $([bool]$lang)"
    if ($lang) {
        $expand = $lang.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        Start-Sleep -Milliseconds 300
        $items = $lang.FindAll($TS::Descendants, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::ListItem)))
        foreach ($item in $items) { Write-Output "  LANG_ITEM $($item.Current.Name)" }
        foreach ($item in $items) {
            if ($item.Current.Name -eq 'English') {
                $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
                break
            }
        }
        $expand.Collapse()
        Start-Sleep -Milliseconds 400
        Snap 'annual-03-language-en.png'
    }

    $next = Find-Button $win 'Next'
    if (-not $next) { $next = Find-Button $win '下一步' }
    Write-Output "NEXT_BTN $([bool]$next)"
    if ($next) {
        $next.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 500
        Snap 'annual-04-homepage.png'

        $next2 = Find-Button $win 'Next'
        if ($next2) {
            $next2.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            Start-Sleep -Milliseconds 500
            Snap 'annual-05-startup.png'

            $next3 = Find-Button $win 'Next'
            if ($next3) {
                $next3.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Milliseconds 500
                Snap 'annual-05b-ai.png'
            }
            $finish = Find-Button $win 'Finish'
            if ($finish) {
                $finish.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
                Start-Sleep -Seconds 3
                Snap 'annual-06-main-en.png'
            }
        }
    }

    $cur = Read-Prefs
    Write-Output "PREFS_AFTER Language=$($cur.Language) WizardCompleted=$($cur.WizardCompleted)"
    $title = Find-Button $win 'More and settings'
    Write-Output "LOCALIZED_MORE_BTN $([bool]$title)"
    $crash = Join-Path $env:TEMP 'chaoguang-crash.log'
    Write-Output "CRASH_LOG $(Test-Path $crash)"
}
finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
}
