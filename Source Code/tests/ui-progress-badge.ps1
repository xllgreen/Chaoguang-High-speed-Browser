param(
    [string]$Exe = 'D:\Chaoguang-High-speed-Browser\Source Code\bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class ProgressUi {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h,int n);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int cx,int cy,uint flags);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk,byte scan,uint flags,UIntPtr extra);
}
"@

$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$seed = @{
    Homepage = 'about:blank'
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

$env:CHAOGUANG_CEF_LOG = '1'
$p = Start-Process -FilePath $Exe -PassThru
function Snap([string]$name) {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
    $path = Join-Path $env:TEMP $name
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $g.Dispose(); $bmp.Dispose()
    Write-Output ('SNAP ' + $path)
}
try {
    Start-Sleep -Seconds 22
    $p.Refresh()
    [ProgressUi]::ShowWindow([IntPtr]$p.MainWindowHandle, 9) | Out-Null
    [ProgressUi]::SetWindowPos([IntPtr]$p.MainWindowHandle, [IntPtr](-1), 0,0,0,0, 0x0003) | Out-Null
    [ProgressUi]::SetWindowPos([IntPtr]$p.MainWindowHandle, [IntPtr](-2), 0,0,0,0, 0x0003) | Out-Null
    [ProgressUi]::keybd_event(0x12,0,0,[UIntPtr]::Zero); [ProgressUi]::keybd_event(0x12,0,2,[UIntPtr]::Zero)
    [ProgressUi]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null
    Start-Sleep -Seconds 2

    $AE=[Windows.Automation.AutomationElement]; $TS=[Windows.Automation.TreeScope]; $CT=[Windows.Automation.ControlType]
    $cond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)),
        (New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Edit)),
            (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, '地址栏')))))
    $addr = $AE::RootElement.FindFirst($TS::Descendants, $cond)
    Write-Output ('ADDR=' + ($null -ne $addr))
    if ($addr) {
        $addr.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('https://www.baidu.com/')
        [ProgressUi]::SetForegroundWindow([IntPtr]$p.MainWindowHandle) | Out-Null
        [ProgressUi]::keybd_event(0x0D,0,0,[UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [ProgressUi]::keybd_event(0x0D,0,2,[UIntPtr]::Zero)
    }
    Start-Sleep -Milliseconds 1300
    Snap 'loading-progress-check.png'
    Start-Sleep -Seconds 12
    Snap 'badge-position-check.png'
    $btnCond = New-Object Windows.Automation.AndCondition(
        (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)),
        (New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Button)),
            (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, '万象星核 NovaBay')))))
    $btn = $AE::RootElement.FindFirst($TS::Descendants, $btnCond)
    Write-Output ('NOVABAY_BTN=' + ($null -ne $btn))
    if ($btn) {
        $br = $btn.Current.BoundingRectangle
        Write-Output ("BTN_RECT=$($br.Left),$($br.Top),$($br.Width),$($br.Height)")
    }
} finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
