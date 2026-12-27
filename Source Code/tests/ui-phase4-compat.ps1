[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeysP4 {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@

$root = Split-Path -Parent $PSScriptRoot
$src = $root
$exe = Join-Path $src 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$backupPath = Join-Path $env:TEMP 'cg-phase4-prefs-backup.json'
$customSearch = 'https://cn.bing.com/search?q='
$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
function Find-InApp($procId, $name, $type) {
    try {
        $cond = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)),
            (New-Object Windows.Automation.AndCondition(
                (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)),
                (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)))))
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $cond)) { return $el }
    } catch {}
    return $null
}
function Any-Text($procId, $needle) {
    try {
        $cond = New-Object Windows.Automation.AndCondition(
            (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)),
            (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Text)))
        foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $cond)) {
            try { if ($el.Current.Name -like ('*' + $needle + '*')) { return $true } } catch {}
        }
    } catch {}
    return $false
}

if (Test-Path $prefsPath) { Copy-Item $prefsPath $backupPath -Force }
$utf8 = New-Object Text.UTF8Encoding($false)
$seed = @{
  Homepage = 'https://www.baidu.com/'; SearchUrl = $customSearch; Theme = 0
  ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $true; ShowHomeButton = $true
  StartupMode = 'homepage'; NewTabMode = 'builtin'; WizardCompleted = $true
  Language = 'zh-CN'; PinnedExtensions = @(); Shortcuts = @{}
}
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 8), $utf8)
$logDir = Join-Path $data 'logs'
$todayLog = Join-Path $logDir ((Get-Date -Format 'yyyyMMdd') + '.log')
$logStartName = if (Test-Path $todayLog) { (Get-Item $todayLog).Name } else { '' }
$logOffset = if (Test-Path $todayLog) { (Get-Item $todayLog).Length } else { 0 }

$proc = $null
try {
  Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue
  $proc = Start-Process -FilePath $exe -PassThru
  $win = $null
  for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 500
    try { $win = $AE::RootElement.FindFirst($TS::Children, (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id))) } catch {}
    if ($win) { break }
  }
  try { $proc.Refresh(); [UiKeysP4]::SetForegroundWindow([IntPtr]$proc.MainWindowHandle) | Out-Null } catch {}

  # 状态提示 Toast 可见且 UIA 可发现（启动时导航反馈会触发 Status.Text，3 秒后自动折叠）
  $toastSeen = $false
  for ($t = 0; $t -lt 40; $t++) {
    if ($null -ne (Find-InApp $proc.Id '状态提示' $CT::Text)) { $toastSeen = $true; break }
    Start-Sleep -Milliseconds 250
  }
  Start-Sleep -Seconds 2
  Check 'window-appears' ($win -ne $null) ''
  Check 'process-alive' (-not $proc.HasExited) ''

  $logText = ''
  if (Test-Path $todayLog) {
    $rotated = ((Get-Item $todayLog).Name -ne $logStartName)
    $fs = [IO.File]::Open($todayLog, 'Open', 'Read', 'ReadWrite')
    try {
      if ($rotated) {
        $logText = (New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)).ReadToEnd()
      } elseif ($fs.Length -gt $logOffset) {
        $fs.Position = $logOffset
        $logText = (New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)).ReadToEnd()
      }
    } finally { $fs.Dispose() }
  }
  Check 'startup-no-retry-abort' ($logText -notlike '*重试导航*') ''
  Check 'startup-homepage-loaded' ($logText -like '*Navigate https://www.baidu.com/*' -and $logText -like '*执行导航 https://www.baidu.com/*') ''
  Check 'no-err-aborted-failure' ($logText -notlike '*LoadError -3*' -and $logText -notlike '*ERR_ABORTED*页面加载失败*') ''

  # 新标签页搜索表单跟随 preferences.SearchUrl（内置扩展索引期间异步生成，轮询等待）
  $newTabFile = Join-Path $data 'newtab\index.html'
  $newTabHtml = ''
  $ntDeadline = (Get-Date).AddSeconds(12)
  while ((Get-Date) -lt $ntDeadline) {
    if (Test-Path $newTabFile) {
      try { $newTabHtml = Get-Content $newTabFile -Raw -Encoding UTF8 } catch { $newTabHtml = '' }
      if ($newTabHtml -like ('*"' + $customSearch + '"*') -and $newTabHtml -notlike '*www.baidu.com/s*') { break }
    }
    Start-Sleep -Milliseconds 400
  }
  Check 'newtab-search-url-follows-preference' ($newTabHtml -like ('*"' + $customSearch + '"*') -and $newTabHtml -notlike '*www.baidu.com/s*') ''

  Check 'status-toast-uia' $toastSeen ''

  # 前台互联网页面渲染
  Check 'internet-page-rendered' (Any-Text $proc.Id '百度') ''

  # 关键承诺实现接线检查
  $xaml = Get-Content (Join-Path $src 'DesktopMainWindow.xaml') -Raw -Encoding UTF8
  $csproj = Get-Content (Join-Path $src 'Chaoguang.Desktop.csproj') -Raw -Encoding UTF8
  $shim = Get-Content (Join-Path $src 'CefCompat\CoreWebView2Shim.cs') -Raw -Encoding UTF8
  $types = Get-Content (Join-Path $src 'CefCompat\CoreTypes.cs') -Raw -Encoding UTF8
  $gestures = Get-Content (Join-Path $src 'DesktopGestures.cs') -Raw -Encoding UTF8
  $loc = Get-Content (Join-Path $src 'DesktopLocalization.cs') -Raw -Encoding UTF8
  Check 'tab-drag-out-wired' ($xaml -like '*TabDroppedOutside*' -and $csproj -like '*DesktopGestures.cs*') ''
  Check 'hover-thumbnail-wired' ($gestures -like '*PageCapture.CaptureViewportAsync*' -and $gestures -like '*Gestures_Attach*') ''
  Check 'web-resource-replacement-wired' ($shim -like '*RaiseWebResourceRequested*' -and $types -like '*SetResponse*') ''
  Check 'download-pause-resume-wired' ($shim -like '*PauseRequested*' -and $shim -like '*ResumeRequested*') ''
  Check 'localization-tri-language-keys' ($loc.Contains('["zh-TW"]') -and $loc.Contains('["en-US"]') -and $loc.Contains('["ja-JP"]') -and $loc.Contains('toast.language.restart')) ''
}
finally {
  if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
  if (Test-Path $backupPath) { Copy-Item $backupPath $prefsPath -Force }
}

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'
