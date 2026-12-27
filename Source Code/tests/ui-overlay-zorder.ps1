[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class OverlayWin {
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
  [DllImport("user32.dll")] public static extern void SwitchToThisWindow(IntPtr h, bool f);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
  [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
}
"@
[OverlayWin]::SetProcessDPIAware() | Out-Null

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$port = 18737
$webDir = Join-Path $env:TEMP ('cg-zorder-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $webDir | Out-Null
# 鲜明的绿色背景用于检测网页内容是否仍然可见（宿主被隐藏时会变成白色/透明）。
[IO.File]::WriteAllText((Join-Path $webDir 'index.html'), '<!doctype html><html><body style="margin:0;background:#2E8B57;color:white;font:48px sans-serif"><div style="padding:40px">WEBPAGE VISIBLE</div></body></html>', (New-Object Text.UTF8Encoding($false)))
Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | ForEach-Object {
    try { Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue } catch {}
}
$server = Start-Process -FilePath 'python' -ArgumentList '-m','http.server',$port,'--bind','127.0.0.1','--directory',$webDir -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 1
$probe = (Invoke-WebRequest -Uri "http://127.0.0.1:$port/index.html" -UseBasicParsing).Content
if ($probe -notlike '*WEBPAGE VISIBLE*') { throw 'local test server not ready' }

$seed = @{
    Homepage = "http://127.0.0.1:$port/index.html"
    StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true
    ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $false
    PinnedExtensions = @('cgb3f96f864386a25ef07cf625bc44')
    Shortcuts = @{}
}
[IO.File]::WriteAllText((Join-Path $data 'preferences.json'), ($seed | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
foreach ($f in 'running.lock','tab-session.json','closed-tabs.json') {
    $fpath = Join-Path $data $f
    if (Test-Path $fpath) { Remove-Item $fpath -Force -ErrorAction SilentlyContinue }
}

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
function Find-ByName($p, $name, $type) {
    $c = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)),
        (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)))
    if ($type) { $c = New-Object Windows.Automation.AndCondition($c, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type))) }
    return $AE::RootElement.FindFirst($TS::Descendants, $c)
}
function Ensure-Foreground {
    $p.Refresh()
    $h = [IntPtr]$p.MainWindowHandle
    if ($h -eq [IntPtr]::Zero) { return $false }
    $fg = [OverlayWin]::GetForegroundWindow()
    $fgPid = [uint32]0
    $fgThread = [OverlayWin]::GetWindowThreadProcessId($fg, [ref]$fgPid)
    # 浏览器主窗口或其自身浮层（MenuFlyout/ContentDialog）已经在前台时不打扰。
    if ($fg -eq $h -or $fgPid -eq [uint32]$p.Id) { return $true }
    $myThread = [OverlayWin]::GetCurrentThreadId()
    for ($try = 0; $try -lt 6; $try++) {
        $fg = [OverlayWin]::GetForegroundWindow()
        $fgThread = [OverlayWin]::GetWindowThreadProcessId($fg, [ref]$fgPid)
        [OverlayWin]::ShowWindow($h, 9) | Out-Null
        [OverlayWin]::AttachThreadInput($myThread, $fgThread, $true) | Out-Null
        [OverlayWin]::SwitchToThisWindow($h, $true)
        [OverlayWin]::SetForegroundWindow($h) | Out-Null
        [OverlayWin]::AttachThreadInput($myThread, $fgThread, $false) | Out-Null
        Start-Sleep -Milliseconds 200
        $afterPid = [uint32]0
        [OverlayWin]::GetWindowThreadProcessId([OverlayWin]::GetForegroundWindow(), [ref]$afterPid) | Out-Null
        if ($afterPid -eq [uint32]$p.Id) { return $true }
    }
    return $false
}
function Snap($name) {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $path = Join-Path $env:TEMP $name
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    return $path
}
function Sample-Pixel([int]$x, [int]$y) {
    if (-not (Ensure-Foreground)) { return $null }
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $c = $bmp.GetPixel($x, $y)
    $g.Dispose(); $bmp.Dispose()
    return $c
}
function Is-Green($c) { return ($null -ne $c -and $c.G -gt 90 -and $c.G -gt $c.R + 40 -and $c.G -gt $c.B + 20) }
function Page-Green([int]$x, [int]$y) { return (Is-Green (Sample-Pixel $x $y)) }

foreach ($img in 'overlay-start.png','overlay-more.png','overlay-settings.png','overlay-extensions.png') {
    $old = Join-Path $env:TEMP $img
    if (Test-Path $old) { Remove-Item $old -Force -ErrorAction SilentlyContinue }
}
# 单实例保护开启后，残留浏览器进程会让新实例直接激活旧窗口并退出；测试前先清理残留进程。
Get-Process -Name 'Chaoguang.Desktop' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
$p = Start-Process -FilePath $exe -PassThru
try {
    Start-Sleep -Seconds 40
    $p.Refresh()
    for ($f = 0; $f -lt 6 -and -not (Ensure-Foreground); $f++) { Start-Sleep -Milliseconds 300 }
    $wr = New-Object OverlayWin+RECT
    [OverlayWin]::GetWindowRect([IntPtr]$p.MainWindowHandle, [ref]$wr) | Out-Null
    $px = $wr.Left + 420; $py = $wr.Top + 560
    Write-Output "WINDOW=$($wr.Left),$($wr.Top),$($wr.Right-$wr.Left),$($wr.Bottom-$wr.Top) PROBE=$px,$py"
    Snap 'overlay-start.png' | Out-Null
    $allBtns = @($AE::RootElement.FindAll($TS::Descendants, (New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)), (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button))))))
    Write-Output ('BUTTONS=' + $allBtns.Count + ' NAMES=' + (($allBtns | ForEach-Object { $_.Current.Name }) -join '|'))
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        if (Page-Green $px $py) { $ready = $true; break }
        Start-Sleep -Milliseconds 500
    }
    Check 'page-visible-before-menu' $ready 'green page'

    $more = Find-ByName $p '更多与设置' $CT::Button
    Check 'more-button-found' ($null -ne $more) ''
    if ($more) {
        Ensure-Foreground | Out-Null
        $more.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 1200
        Snap 'overlay-more.png' | Out-Null
        Check 'page-visible-with-more-menu' (Page-Green $px $py) 'green page behind More menu'
        Check 'more-menu-not-covered' (-not (Is-Green (Sample-Pixel ($wr.Right - 130) ($wr.Top + 330)))) 'More menu rendered above page'
        $settingsItem = Find-ByName $p '设置' $CT::MenuItem
        if (-not $settingsItem) { $settingsItem = Find-ByName $p '设置' $null }
        Check 'more-menu-has-settings' ($null -ne $settingsItem) ''
        if ($settingsItem) {
            $settingsItem.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
            Start-Sleep -Milliseconds 1500
            Snap 'overlay-settings.png' | Out-Null
            Check 'page-visible-beside-settings' (Page-Green ($wr.Left + 60) ($wr.Bottom - 60)) 'green page snapshot beside Settings dialog'
            Check 'settings-not-covered' (-not (Is-Green (Sample-Pixel $px $py))) 'Settings dialog rendered above page'
            $homeField = Find-ByName $p '主页地址（启动、新标签页使用）' $null
            Check 'settings-dialog-visible' ($null -ne $homeField) ''
            $close = Find-ByName $p '关闭' $CT::Button
            Check 'settings-close-button-visible' ($null -ne $close) ''
            if ($close) { $close.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 700 }
        }
    }

    $extBtn = Find-ByName $p '扩展' $CT::Button
    Check 'extensions-button-found' ($null -ne $extBtn) ''
    if ($extBtn) {
        $extBtn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 1200
        Snap 'overlay-extensions.png' | Out-Null
        Check 'page-visible-with-extensions-menu' (Page-Green $px $py) 'green page behind extensions menu'
    }

    [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
    Start-Sleep -Milliseconds 800
    Check 'page-restored-after-close' (Page-Green $px $py) 'green page'
} finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    if (-not $server.HasExited) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
}
$results | ForEach-Object { $_ }
$fail = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $fail) + ' passed, ' + $fail + ' failed'
