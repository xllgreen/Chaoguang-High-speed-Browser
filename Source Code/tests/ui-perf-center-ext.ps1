param(
    [string]$Exe = 'D:\Chaoguang-High-speed-Browser\Source Code\bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe',
    [string]$ShotName = 'perf-center-ext.png'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class RectHelper {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
}
"@

$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$seed = @{
    Homepage = 'https://www.baidu.com/'
    StartupMode = 'homepage'
    NewTabMode = 'homepage'
    WizardCompleted = $true
    ShowTabs = $true
    ShowStatus = $true
    ShowBookmarks = $false
    PinnedExtensions = @('cgb3f96f864386a25ef07cf625bc44')
    Shortcuts = @{}
}
[IO.File]::WriteAllText((Join-Path $data 'preferences.json'), ($seed | ConvertTo-Json -Depth 8), (New-Object Text.UTF8Encoding($false)))
Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $data 'tab-session.json') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $data 'cef-debug.log') -Force -ErrorAction SilentlyContinue

$env:CHAOGUANG_CEF_LOG = '1'
$p = Start-Process -FilePath $Exe -PassThru
try {
    Start-Sleep -Seconds 20
    $p.Refresh()
    $AE = [Windows.Automation.AutomationElement]
    $TS = [Windows.Automation.TreeScope]
    $CT = [Windows.Automation.ControlType]
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)),
        (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Window)))
    $r = New-Object RectHelper+RECT
    [RectHelper]::GetWindowRect([IntPtr]$p.MainWindowHandle, [ref]$r) | Out-Null
    $sr = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    Write-Output ("WINDOW=$($r.Left),$($r.Top),$($r.Right - $r.Left),$($r.Bottom - $r.Top) SCREEN=$($sr.Width)x$($sr.Height)")
    Write-Output ("CENTERED marginX=$($r.Left - $sr.Left) marginY=$($r.Top - $sr.Top) rightGap=$($sr.Right - $r.Right) bottomGap=$($sr.Bottom - $r.Bottom)")
    $btnCond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)),
        (New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)),
            (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, '万象星核 NovaBay')))))
    $btn = $AE::RootElement.FindFirst($TS::Descendants, $btnCond)
    Write-Output ('NOVABAY_BTN=' + ($null -ne $btn))
    if ($btn) { $btn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Write-Output 'INVOKED' }
    Start-Sleep -Seconds 22
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $path = Join-Path $env:TEMP $ShotName
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Output ('SNAP ' + $path)
} finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
