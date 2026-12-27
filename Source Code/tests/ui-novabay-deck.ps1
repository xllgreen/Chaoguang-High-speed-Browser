param(
    [string]$Exe = 'D:\Chaoguang-High-speed-Browser\Source Code\bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe',
    [string]$Homepage = 'https://example.com/',
    [string]$ShotName = 'novabay-deck-mouse.png',
    [int]$StartupWait = 22,
    [int]$AfterClickWait = 12
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class DeckMouse {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h,int n);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,uint d,UIntPtr e);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk,byte scan,uint flags,UIntPtr extra);
}
"@

$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$seed = @{
    Homepage = $Homepage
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
    Start-Sleep -Seconds $StartupWait
    $p.Refresh()
    [DeckMouse]::ShowWindow([IntPtr]$p.MainWindowHandle, 9) | Out-Null
    [DeckMouse]::keybd_event(0x12, 0, 0, [UIntPtr]::Zero)
    [DeckMouse]::keybd_event(0x12, 0, 2, [UIntPtr]::Zero)
    [DeckMouse]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null

    $AE = [Windows.Automation.AutomationElement]
    $TS = [Windows.Automation.TreeScope]
    $CT = [Windows.Automation.ControlType]
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)),
        (New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)),
            (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, '万象星核 NovaBay')))))
    $btn = $AE::RootElement.FindFirst($TS::Descendants, $cond)
    Write-Output ('BTN=' + ($null -ne $btn))
    if ($btn) {
        $r = $btn.Current.BoundingRectangle
        $x = [int]($r.Left + $r.Width / 2)
        $y = [int]($r.Top + $r.Height / 2)
        $screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        Write-Output ("SCREEN=$($screen.Width)x$($screen.Height) RECT=$($r.Left),$($r.Top),$($r.Width),$($r.Height)")
        $btn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output 'INVOKED'
    }
    Start-Sleep -Seconds $AfterClickWait
    [DeckMouse]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null
    Start-Sleep -Seconds 1
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $path = Join-Path $env:TEMP $ShotName
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Output ('SNAP ' + $path)
    $cefLog = Join-Path $data 'cef-debug.log'
    if (Test-Path $cefLog) {
        $lines = Get-Content $cefLog | Select-String 'INFO:CONSOLE' | Select-Object -Last 25
        Write-Output '---CONSOLE---'
        $lines | ForEach-Object { Write-Output $_.Line }
    }
} finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
