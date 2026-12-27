[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class EdgeWin {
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
[EdgeWin]::SetProcessDPIAware() | Out-Null

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$port = 18741
$webDir = Join-Path $env:TEMP ('cg-edge-ext-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $webDir | Out-Null
[IO.File]::WriteAllText((Join-Path $webDir 'index.html'), '<!doctype html><html><body style="margin:0;background:#2E8B57;color:white;font:48px sans-serif"><div style="padding:40px">WEBPAGE VISIBLE</div></body></html>', (New-Object Text.UTF8Encoding($false)))
Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue | ForEach-Object {
    try { Stop-Process -Id $_.OwningProcess -Force -ErrorAction SilentlyContinue } catch {}
}
$server = Start-Process -FilePath 'python' -ArgumentList '-m','http.server',$port,'--bind','127.0.0.1','--directory',$webDir -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 1
if ((Invoke-WebRequest -Uri "http://127.0.0.1:$port/index.html" -UseBasicParsing).Content -notlike '*WEBPAGE VISIBLE*') { throw 'server not ready' }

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
foreach ($img in 'edge-ext-menu.png','edge-pinned-popup.png') {
    $old = Join-Path $env:TEMP $img
    if (Test-Path $old) { Remove-Item $old -Force -ErrorAction SilentlyContinue }
}

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
function Find-ByName($name, $type) {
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
    $fg = [EdgeWin]::GetForegroundWindow()
    $fgPid = [uint32]0
    $fgThread = [EdgeWin]::GetWindowThreadProcessId($fg, [ref]$fgPid)
    if ($fg -eq $h -or $fgPid -eq [uint32]$p.Id) { return $true }
    $myThread = [EdgeWin]::GetCurrentThreadId()
    for ($try = 0; $try -lt 6; $try++) {
        $fg = [EdgeWin]::GetForegroundWindow()
        $fgThread = [EdgeWin]::GetWindowThreadProcessId($fg, [ref]$fgPid)
        [EdgeWin]::ShowWindow($h, 9) | Out-Null
        [EdgeWin]::AttachThreadInput($myThread, $fgThread, $true) | Out-Null
        [EdgeWin]::SwitchToThisWindow($h, $true)
        [EdgeWin]::SetForegroundWindow($h) | Out-Null
        [EdgeWin]::AttachThreadInput($myThread, $fgThread, $false) | Out-Null
        Start-Sleep -Milliseconds 200
        $afterPid = [uint32]0
        [EdgeWin]::GetWindowThreadProcessId([EdgeWin]::GetForegroundWindow(), [ref]$afterPid) | Out-Null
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
function Green-At([int]$x, [int]$y) {
    if (-not (Ensure-Foreground)) { return $false }
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $c = $bmp.GetPixel($x, $y)
    $g.Dispose(); $bmp.Dispose()
    return ($c.G -gt 90 -and $c.G -gt $c.R + 40 -and $c.G -gt $c.B + 20)
}

Get-Process -Name 'Chaoguang.Desktop' -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 800
$p = Start-Process -FilePath $exe -PassThru
try {
    Start-Sleep -Seconds 28
    Ensure-Foreground | Out-Null
    $wr = New-Object EdgeWin+RECT
    [EdgeWin]::GetWindowRect([IntPtr]$p.MainWindowHandle, [ref]$wr) | Out-Null
    $leftProbeX = $wr.Left + 60; $leftProbeY = $wr.Bottom - 60
    $rightProbeX = $wr.Right - 60; $rightProbeY = $wr.Bottom - 60
    Write-Output "WINDOW=$($wr.Left),$($wr.Top),$($wr.Right-$wr.Left),$($wr.Bottom-$wr.Top)"
    for ($i = 0; $i -lt 12; $i++) {
        if (Green-At $leftProbeX $leftProbeY) { break }
        Start-Sleep -Milliseconds 500
    }

    Snap 'edge-before-click.png' | Out-Null
    $all = @($AE::RootElement.FindAll($TS::Descendants, (New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)), (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button))))))
    Write-Output ('BUTTONS_BEFORE=' + $all.Count + ' NAMES=' + (($all | ForEach-Object { $_.Current.Name }) -join '|'))
    $extBtn = Find-ByName '扩展' $CT::Button
    Check 'extensions-button-found' ($null -ne $extBtn) ''
    if ($extBtn) {
        Ensure-Foreground | Out-Null
        $extBtn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 1200
        Snap 'edge-ext-menu.png' | Out-Null
        Check 'menu-has-manage-extensions' ($null -ne (Find-ByName '管理扩展' $null)) ''
        Check 'menu-has-import-crx' ($null -ne (Find-ByName '导入 CRX…' $null)) ''
        Check 'menu-has-extension-entry' ($null -ne (Find-ByName '万象星核 NovaBay' $null)) ''
        Check 'page-visible-left-of-menu' (Green-At $leftProbeX $leftProbeY) ''
        Check 'page-visible-right-of-menu' (Green-At $rightProbeX $rightProbeY) ''
        [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
        Start-Sleep -Milliseconds 500
    }

    $nova = Find-ByName '万象星核 NovaBay' $CT::Button
    Check 'pinned-novabay-found' ($null -ne $nova) ''
    if ($nova) {
        Ensure-Foreground | Out-Null
        $nova.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 2
        Snap 'edge-pinned-popup.png' | Out-Null
        Check 'page-visible-beside-pinned-popup-left' (Green-At $leftProbeX $leftProbeY) ''
        Check 'page-visible-beside-pinned-popup-right' (Green-At $rightProbeX $rightProbeY) ''
        [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
        Start-Sleep -Milliseconds 800
        Check 'page-restored-after-esc' (Green-At $leftProbeX $leftProbeY) ''
    }
} finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    if (-not $server.HasExited) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
}
$results | ForEach-Object { $_ }
$fail = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $fail) + ' passed, ' + $fail + ' failed'
