[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class AnnualFeaturesUi {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    public static void ClickAt(int x, int y) { SetCursorPos(x, y); mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero); mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero); }
}
"@
[AnnualFeaturesUi]::SetProcessDPIAware() | Out-Null

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$crashLog = Join-Path $env:TEMP 'chaoguang-crash.log'
$AE = [Windows.Automation.AutomationElement]
$TS = [Windows.Automation.TreeScope]
$CT = [Windows.Automation.ControlType]

$results = New-Object System.Collections.Generic.List[string]
function Check([string]$name, [bool]$ok, [string]$detail) {
    $tag = if ($ok) { 'PASS' } else { 'FAIL' }
    $results.Add("$tag : $name : $detail")
    Write-Output "$tag : $name : $detail"
}
function Windows-Of($pidVal) {
    # 包含主窗口及其拥有的 XAML 浮层/对话框窗口（UIA 中它们嵌套在所有者下，不属于 Desktop 直接子节点）。
    $list = New-Object System.Collections.Generic.List[object]
    $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $pidVal)
    foreach ($w in $AE::RootElement.FindAll($TS::Children, $cond)) {
        $list.Add($w)
        foreach ($child in $w.FindAll($TS::Descendants, $cond)) {
            if ($child.Current.ControlType.ProgrammaticName -eq 'ControlType.Window') { $list.Add($child) }
        }
    }
    return $list
}
function Find-El($pidVal, [string]$name, [string]$type) {
    foreach ($w in (Windows-Of $pidVal)) {
        try {
            if ([string]::IsNullOrEmpty($type)) {
                $c = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)
            } else {
                $c = New-Object Windows.Automation.AndCondition(
                    (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)),
                    (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [Windows.Automation.ControlType]::$type)))
            }
            $el = $w.FindFirst($TS::Descendants, $c)
            if ($el) { return $el }
        } catch {}
    }
    return $null
}
function Click-El($el) {
    if ($el) { try { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); return $true } catch {} }
    return $false
}
function Click-Name($pidVal, [string]$name, [string]$type = 'Button') { return (Click-El (Find-El $pidVal $name $type)) }
function Any-Text($pidVal, [string]$needle) {
    try {
        $c = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $pidVal)),
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Text)))
        foreach ($t in $AE::RootElement.FindAll($TS::Descendants, $c)) {
            if ($t.Current.Name -and $t.Current.Name.Contains($needle)) { return $true }
        }
    } catch {}
    return $false
}

New-Item -ItemType Directory -Force -Path $data | Out-Null
$prefs = [PSCustomObject]@{
    Homepage = 'https://www.baidu.com/'
    SearchUrl = 'https://www.baidu.com/s?wd='
    Theme = 0
    Language = 'zh-CN'
    WizardCompleted = $true
    ShowHomeButton = $false
    ShowBookmarks = $false
    ShowTabs = $true
}
[IO.File]::WriteAllText($prefsPath, ($prefs | ConvertTo-Json -Depth 10), (New-Object Text.UTF8Encoding($false)))
[IO.File]::WriteAllText((Join-Path $data 'bookmarks.json'), '[]', (New-Object Text.UTF8Encoding($false)))
try { Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue } catch {}
if (Test-Path $crashLog) { Remove-Item $crashLog -Force }

$p = Start-Process -FilePath $exe -PassThru
for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 400
    $p.Refresh()
    if ($p.MainWindowHandle -ne [IntPtr]::Zero) { [AnnualFeaturesUi]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null; break }
}
Start-Sleep -Seconds 6

try {
    $vi = (Get-Item $exe).VersionInfo
    Check 'version-3.0.0' ($vi.ProductVersion -like '3.0.0*' -or $vi.FileVersion -like '3.0.0*') ("ProductVersion=$($vi.ProductVersion) FileVersion=$($vi.FileVersion)")
    $outDir = Split-Path -Parent $exe
    Check 'cef-native-bundled' ((Test-Path (Join-Path $outDir 'libcef.dll')) -and (Test-Path (Join-Path $outDir 'CefSharp.BrowserSubprocess.exe'))) 'libcef.dll + BrowserSubprocess'
    $csprojText = Get-Content (Join-Path $root 'Chaoguang.Desktop.csproj') -Raw
    Check 'no-webview2-package-reference' (($csprojText -match 'CefSharp\.WinForms\.NETCore') -and -not ($csprojText -match 'PackageReference Include="Microsoft\.Web\.WebView2"')) 'csproj references CefSharp only'
    Check 'window-appears' ($p.MainWindowHandle -ne [IntPtr]::Zero) 'hwnd'
    Check 'startup-homepage' ((Find-El $p.Id '地址栏' 'Edit').Current.Name -ne $null) 'address-bar-present'
    Check 'home-button-hidden-by-default' ($null -eq (Find-El $p.Id '主页' 'Button')) 'AutomationName=主页'
    Check 'zoom-chip-hidden-at-100' ($null -eq (Find-El $p.Id '网页缩放' 'Button')) 'AutomationName=网页缩放'
    Check 'bookmark-bar-hidden-with-no-bookmarks' (-not (Any-Text $p.Id 'Bing')) 'no bookmark items'
    Check 'extensions-button-present' ($null -ne (Find-El $p.Id '扩展' 'Button')) 'AutomationName=扩展'
    Check 'downloads-button-present' ($null -ne (Find-El $p.Id '下载' 'Button')) 'AutomationName=下载'
    Check 'more-button-present' ($null -ne (Find-El $p.Id '更多与设置' 'Button')) 'AutomationName=更多与设置'
    Check 'site-info-button-present' ($null -ne (Find-El $p.Id '站点信息' 'Button')) 'AutomationName=站点信息'

    $downloadOpened = Click-Name $p.Id '下载'
    Start-Sleep -Milliseconds 700
    Check 'download-sidebar-opens' ($downloadOpened -and (Any-Text $p.Id '下载中心')) 'slide-out sidebar'
    Click-Name $p.Id '下载' | Out-Null
    Start-Sleep -Milliseconds 400

    $siteOpened = Click-Name $p.Id '站点信息'
    Start-Sleep -Milliseconds 700
    Check 'site-info-detail' ($siteOpened -and ((Any-Text $p.Id '证书') -or (Any-Text $p.Id 'Cookie'))) 'certificate/permissions/cookie'
    # close any popup
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 400

    $extOpened = Click-Name $p.Id '扩展'
    Start-Sleep -Milliseconds 900
    Check 'extensions-page-opens' ($extOpened -and ((Any-Text $p.Id '管理扩展') -or (Any-Text $p.Id '导入 CRX'))) 'CEF extension manager'
    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 400

    $moreOpened = Click-Name $p.Id '更多与设置'
    Start-Sleep -Milliseconds 700
    $settingsItem = Find-El $p.Id '设置' ''
    Check 'more-menu-contains-settings' ($moreOpened -and ($settingsItem -ne $null)) 'settings merged into ... menu'
    if ($settingsItem) {
        $clicked = Click-El $settingsItem
        Write-Output "SETTINGS_CLICKED $clicked TYPE=$($settingsItem.Current.ControlType.ProgrammaticName)"
        Start-Sleep -Milliseconds 1200
        Check 'settings-dialog-opens' (Any-Text $p.Id '设置') 'left-nav + about-last verified visually'
        # WinUI ContentDialog 的内部控件不暴露给 UIA：点击「搜索与外观」保存截图以核对「界面语言」。
        $wr = New-Object AnnualFeaturesUi+RECT
        [AnnualFeaturesUi]::GetWindowRect([IntPtr]$p.MainWindowHandle, [ref]$wr) | Out-Null
        $cx = [int](($wr.Left + $wr.Right) / 2); $cy = [int](($wr.Top + $wr.Bottom) / 2)
        [AnnualFeaturesUi]::ClickAt($cx - 335, $cy - 262)
        Start-Sleep -Milliseconds 700
        $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
        $bmp.Save((Join-Path $env:TEMP 'annual-settings-language.png'), [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        Write-Output "SNAP annual-settings-language.png"
        [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    }

    $logFile = Get-ChildItem (Join-Path $data 'logs') -Filter '*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    $logText = if ($logFile) { [IO.File]::ReadAllText($logFile.FullName, [Text.Encoding]::UTF8) } else { '' }
    Check 'cef-engine-initialized' ($logText -match '独立 CEF 内核已初始化') 'startup log'
    Check 'cef-mv3-background-started' ($logText -match '已启动后台上下文.*MV3') 'MV3 service worker'
    Check 'no-crash-log' (-not (Test-Path $crashLog)) 'chaoguang-crash.log'

    $passed = @($results | Where-Object { $_ -like 'PASS*' }).Count
    $failed = @($results | Where-Object { $_ -like 'FAIL*' }).Count
    Write-Output "SUMMARY: $passed passed, $failed failed"
}
finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
}
