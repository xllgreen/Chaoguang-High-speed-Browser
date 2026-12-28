[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiNewFeat {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$log = Join-Path $env:TEMP 'chaoguang-crash.log'
$utf8 = New-Object Text.UTF8Encoding($false)
$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }

New-Item -ItemType Directory -Force -Path $data | Out-Null
Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $data 'tab-session.json') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $data 'tab-groups.json') -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $data 'usage-stats.json') -Force -ErrorAction SilentlyContinue
if (Test-Path $log) { Remove-Item $log -Force }
# 构造过去 400 天的本地时长数据，用于验证周/月/年统计图
$usage = @{}
for ($d = 0; $d -lt 400; $d++) {
  $day = (Get-Date).AddDays(-$d).ToString('yyyy-MM-dd')
  $s = ($d % 10 + 1) * 360
  $usage[$day] = @{ Seconds = @{ 'www.w3.org' = $s; 'cn.bing.com' = [int]($s / 2) }; Visits = @{ 'www.w3.org' = 2; 'cn.bing.com' = 1 } }
}
[IO.File]::WriteAllText((Join-Path $data 'usage-stats.json'), ($usage | ConvertTo-Json -Depth 6 -Compress), $utf8)
[IO.File]::WriteAllText((Join-Path $data 'bookmarks.json'),
  '[{"Title":"Bing","Url":"https://cn.bing.com/","Folder":""},{"Title":"W3C","Url":"https://www.w3.org/","Folder":"工作"}]', $utf8)
[IO.File]::WriteAllText((Join-Path $data 'history.json'),
  '[{"Title":"W3C 首页","Url":"https://www.w3.org/","Visited":"2026-12-28T10:00:00"},{"Title":"Bing 首页","Url":"https://cn.bing.com/","Visited":"2026-12-28T10:01:00"}]', $utf8)
$seed = @{
  Homepage = 'https://www.baidu.com/'; SearchUrl = 'https://www.baidu.com/s?wd='; Theme = 0
  ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $true; ShowHomeButton = $false
  StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true
  Language = 'zh-CN'; PinnedExtensions = @(); Shortcuts = @{}
}
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 8), $utf8)

$AE = [Windows.Automation.AutomationElement]
$TS = [Windows.Automation.TreeScope]
$CT = [Windows.Automation.ControlType]
$proc = $null
function Find-Name($name, $type = $null) {
  $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id)
  $c2 = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)
  if ($type) { $c2 = New-Object Windows.Automation.AndCondition($c2, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type))) }
  return $AE::RootElement.FindFirst($TS::Descendants, (New-Object Windows.Automation.AndCondition($cond, $c2)))
}
function Find-All($type) {
  $cond = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id)), (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
  return $AE::RootElement.FindAll($TS::Descendants, $cond)
}
function Find-NameMatches($pattern) {
  $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id)
  $found = New-Object System.Collections.Generic.List[string]
  foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $cond)) {
    try { if ($el.Current.Name -match $pattern) { $found.Add($el.Current.Name) } } catch {}
  }
  return $found
}
function Wait-Name($name, $seconds = 8, $type = $null) {
  $deadline = (Get-Date).AddSeconds($seconds)
  while ((Get-Date) -lt $deadline) {
    $el = Find-Name $name $type
    if ($el) { return $el }
    Start-Sleep -Milliseconds 250
  }
  return $null
}
function Invoke-Name($name, $type = $null) {
  $el = Find-Name $name $type
  if ($el) { try { $el.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); return $true } catch {} }
  return $false
}
function Set-Value($name, $text) {
  $el = Find-Name $name $CT::Edit
  if (-not $el) { return $false }
  try { $el.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($text); return $true } catch {}
  return $false
}
function More($item) {
  for ($try = 0; $try -lt 3; $try++) {
    [UiNewFeat]::SetForegroundWindow([IntPtr]$proc.MainWindowHandle) | Out-Null
    Invoke-Name '更多与设置' | Out-Null
    Start-Sleep -Milliseconds 450
    if (Invoke-Name $item) { return $true }
    Start-Sleep -Milliseconds 400
  }
  return $false
}
function CloseDialog() {
  Invoke-Name '关闭' | Out-Null
  $titles = @('收藏夹', '标签页组', '上网时长统计', '新建标签页组', '编辑收藏', '重命名文件夹', '新建文件夹', '删除分组', '清除上网时长统计', '编辑标签页组')
  $deadline = (Get-Date).AddSeconds(5)
  while ((Get-Date) -lt $deadline) {
    $open = $false
    foreach ($el in (Find-All $CT::Window)) { if ($titles -contains $el.Current.Name) { $open = $true; break } }
    if (-not $open) { return }
    Start-Sleep -Milliseconds 200
  }
}
try {
  $proc = Start-Process -FilePath $exe -PassThru
  $win = $null
  for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 500
    try { $win = $AE::RootElement.FindFirst($TS::Children, (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id))) } catch {}
    if ($win) { break }
  }
  Check 'window-appears' ($null -ne $win) ''
  Start-Sleep -Seconds 3
  if (Find-Name '恢复之前的页面') { Invoke-Name '恢复之前的页面' | Out-Null; Start-Sleep -Seconds 2 }

  # ---- 1. 收藏夹 ----
  $folderBtn = Find-Name '📁 工作'
  Check 'bookmark-bar-folder-button' ($null -ne $folderBtn) ''
  if ($folderBtn) {
    $folderBtn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Check 'bookmark-bar-folder-menu' ($null -ne (Wait-Name 'W3C' 4 $CT::MenuItem)) ''
    CloseDialog
  }

  More '收藏夹' | Out-Null
  Check 'bookmarks-manager-opens' ($null -ne (Wait-Name '新建文件夹')) ''
  Invoke-Name '新建文件夹' | Out-Null
  Check 'new-folder-dialog' ($null -ne (Wait-Name '新建文件夹' 6 $CT::Window)) ''
  Set-Value '文件夹名称（可用 / 表示多级）' '测试/子目录' | Out-Null
  Invoke-Name '创建' | Out-Null
  Check 'folder-created-and-manager-reopened' ($null -ne (Wait-Name '文件夹：测试/子目录')) ''

  Invoke-Name '文件夹：全部收藏' | Out-Null
  Start-Sleep -Milliseconds 300
  Set-Value '搜索收藏' 'W3C' | Out-Null
  Start-Sleep -Milliseconds 400
  Check 'bookmarks-search' ($null -ne (Find-Name '编辑收藏：W3C')) ''
  Set-Value '搜索收藏' '' | Out-Null
  Start-Sleep -Milliseconds 400

  Check 'edit-bookmark-dialog' ((Invoke-Name '编辑收藏：Bing') -and ($null -ne (Wait-Name '编辑收藏' 6 $CT::Window))) ''
  Set-Value '名称' 'Bing编辑' | Out-Null
  Invoke-Name '保存' | Out-Null
  Check 'bookmark-edited' ($null -ne (Wait-Name '编辑收藏：Bing编辑')) ''
  CloseDialog
  Start-Sleep -Milliseconds 400

  # ---- 2. 标签页组 ----
  More '管理标签页组…' | Out-Null
  Check 'groups-manager-opens' ($null -ne (Wait-Name '＋ 新建分组')) ''
  Invoke-Name '＋ 新建分组' | Out-Null
  Check 'create-group-dialog' ($null -ne (Wait-Name '新建标签页组' 6 $CT::Window)) ''
  Set-Value '分组名称' '项目A' | Out-Null
  Invoke-Name '创建' | Out-Null
  Check 'group-created' ($null -ne (Wait-Name '项目A（0 个标签）')) ''
  CloseDialog
  Start-Sleep -Milliseconds 400

  # 右键标签 -> 标签页组 -> 项目A
  $tabItem = Find-All $CT::TabItem | Select-Object -First 1
  if ($tabItem) {
    $r = $tabItem.Current.BoundingRectangle
    [UiNewFeat]::SetForegroundWindow([IntPtr]$proc.MainWindowHandle) | Out-Null
    [UiNewFeat]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2)) | Out-Null
    Start-Sleep -Milliseconds 150
    [UiNewFeat]::mouse_event(0x0008, 0, 0, 0, [UIntPtr]::Zero)
    [UiNewFeat]::mouse_event(0x0010, 0, 0, 0, [UIntPtr]::Zero)
  }
  $groupSub = Wait-Name '标签页组' 5 $CT::MenuItem
  Check 'tab-context-group-submenu' ($null -ne $groupSub) ''
  if ($groupSub) {
    try { $groupSub.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand() } catch {
      $r2 = $groupSub.Current.BoundingRectangle
      [UiNewFeat]::SetCursorPos([int]($r2.X + $r2.Width / 2), [int]($r2.Y + $r2.Height / 2)) | Out-Null
    }
    Check 'tab-context-group-entry' ($null -ne (Wait-Name '项目A' 4 $CT::MenuItem)) ''
    Invoke-Name '项目A' $CT::MenuItem | Out-Null
    Start-Sleep -Milliseconds 1200
  }
  Start-Sleep -Milliseconds 800
  More '管理标签页组…' | Out-Null
  Check 'group-has-one-tab' ($null -ne (Wait-Name '项目A（1 个标签）')) ''
  CloseDialog
  Start-Sleep -Milliseconds 400

  # 新建分组外标签以便折叠
  $tabsBefore = (Find-All $CT::TabItem).Count
  More '新建标签页' | Out-Null
  Start-Sleep -Milliseconds 700
  Check 'outside-tab-created' ((Find-All $CT::TabItem).Count -gt $tabsBefore) ''
  More '管理标签页组…' | Out-Null
  Check 'groups-manager-reopened' ($null -ne (Wait-Name '项目A（1 个标签）')) ''
  Invoke-Name '折叠' | Out-Null
  $chip = Wait-Name '展开标签页组：项目A' 4
  Check 'group-collapsed-chip' ($null -ne $chip) ''
  if ($chip) {
    Invoke-Name '展开标签页组：项目A' $CT::Button | Out-Null
    Start-Sleep -Milliseconds 700
    Check 'group-expanded-after-chip-click' ($null -eq (Find-Name '展开标签页组：项目A' $CT::Button)) ''
  }
  CloseDialog
  Start-Sleep -Milliseconds 400

  # ---- 3. 上网时长统计（含周/月/年总结与统计图） ----
  Check 'startup-placeholder-gone' ($null -eq (Find-Name '启动加载中')) ''
  More '上网时长统计' | Out-Null
  Check 'usage-stats-opens' ($null -ne (Wait-Name '今日上网时长')) ''
  Invoke-Name '周总结标签' | Out-Null
  Start-Sleep -Milliseconds 400
  Check 'week-summary' ($null -ne (Find-Name '本周每日时长分布')) ''
  Check 'week-chart-bars' ((Find-NameMatches '周[一二三四五六日]：').Count -ge 7) ''
  Invoke-Name '上一周期' | Out-Null
  Start-Sleep -Milliseconds 350
  Check 'week-previous-period' ($null -ne (Find-Name '本周每日时长分布')) ''
  Invoke-Name '下一周期' | Out-Null
  Invoke-Name '月总结标签' | Out-Null
  Start-Sleep -Milliseconds 400
  Check 'month-summary' ($null -ne (Find-Name '本月每日时长分布')) ''
  Check 'month-chart-bars' ((Find-NameMatches '月\d{1,2}日：').Count -ge 28) ''
  Invoke-Name '年总结标签' | Out-Null
  Start-Sleep -Milliseconds 400
  Check 'year-summary' ($null -ne (Find-Name '本年每月时长分布')) ''
  Check 'year-chart-bars' ((Find-NameMatches '^\d{4}年\d{1,2}月：').Count -eq 12) ''
  Invoke-Name '今日概览标签' | Out-Null
  Start-Sleep -Milliseconds 300
  Set-Value '每日上网时长提醒（分钟，0 表示关闭）' '25' | Out-Null
  Invoke-Name '保存提醒设置' | Out-Null
  Start-Sleep -Milliseconds 400
  Check 'usage-limit-saved' ($null -ne (Find-Name '已设置每日提醒阈值：25 分钟。')) ''
  Invoke-Name '清除统计数据' | Out-Null
  Start-Sleep -Milliseconds 600
  Check 'usage-clear-confirm' ($null -ne (Wait-Name '清除上网时长统计' 4 $CT::Window)) ''
  Invoke-Name '清除' $CT::Button | Out-Null
  Check 'usage-stats-reopens-after-clear' ($null -ne (Wait-Name '今日上网时长')) ''
  CloseDialog
  Start-Sleep -Milliseconds 400

  # ---- 4. 历史记录精细管理 ----
  More '历史记录' | Out-Null
  Check 'history-submenu' ($null -ne (Wait-Name '最近记录（打开侧边栏）' 5 $CT::MenuItem)) ''
  Invoke-Name '最近记录（打开侧边栏）' | Out-Null
  Check 'history-site-filter' ($null -ne (Wait-Name '按站点筛选历史')) ''
  $delBtn = Find-Name '删除历史记录：Bing 首页' $CT::Button
  Check 'history-delete-single-item' ($null -ne $delBtn) ''
  if ($delBtn) {
    $delBtn.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 500
    Check 'history-item-removed' ($null -eq (Find-Name '删除历史记录：Bing 首页' $CT::Button)) ''
  }

  # ---- 5. 下载 ----
  More '下载' | Out-Null
  Check 'download-clear-completed-button' ($null -ne (Wait-Name '清空已完成下载记录')) ''
  Check 'no-crash-log' (-not (Test-Path $log)) ''
}
finally {
  if ($proc) { try { $proc.Kill() } catch {} }
  foreach ($line in $results) { Write-Output $line }
  $failed = ($results | Where-Object { $_ -like 'FAIL*' }).Count
  Write-Output "SUMMARY: $($results.Count - $failed) passed, $failed failed"
}
