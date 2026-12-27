[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class UiKeysExt {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
}
"@

$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$backupPath = Join-Path $env:TEMP 'cg-ext-apis-prefs-backup.json'
$reportPath = Join-Path $env:TEMP 'cg-ext-apis-report.jsonl'
$port = 18765 + (Get-Random -Minimum 0 -Maximum 500)
$baseUrl = "http://127.0.0.1:$port/"
$extRoot = Join-Path $data 'Extensions'

if (Test-Path $prefsPath) { Copy-Item $prefsPath $backupPath -Force }
if (Test-Path $reportPath) { Remove-Item $reportPath -Force }
if (Test-Path $extRoot) { Remove-Item $extRoot -Recurse -Force -ErrorAction SilentlyContinue }
foreach ($f in 'tab-session.json','closed-tabs.json') { $p = Join-Path $data $f; if (Test-Path $p) { Remove-Item $p -Force } }

$utf8 = New-Object Text.UTF8Encoding($false)
$alphaDir = Join-Path $extRoot 'TestExtAlpha'
$betaDir = Join-Path $extRoot 'TestExtBeta'
New-Item -ItemType Directory -Force -Path (Join-Path $alphaDir '_locales\zh-CN') | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $betaDir '_locales\zh-CN') | Out-Null

[IO.File]::WriteAllText((Join-Path $alphaDir 'manifest.json'), '{
  "manifest_version": 3, "name": "Alpha Test", "version": "1.0",
  "description": "MV3 API probe", "default_locale": "zh-CN",
  "permissions": ["storage","tabs","contextMenus","notifications","scripting","declarativeNetRequest"],
  "host_permissions": ["http://127.0.0.1:__PORT__/*"],
  "background": {"service_worker": "sw.js"},
  "action": {"default_title": "Alpha Tool"},
  "content_scripts": [{"matches": ["http://127.0.0.1:__PORT__/*"], "js": ["content.js"]}]
}'.Replace('__PORT__', "$port"), $utf8)
[IO.File]::WriteAllText((Join-Path $alphaDir '_locales\zh-CN\messages.json'), '{"greeting":{"message":"Alpha 你好"}}', $utf8)
[IO.File]::WriteAllText((Join-Path $alphaDir 'sw.js'), @'
function bgReport(tag, body) { return fetch('http://127.0.0.1:__PORT__/report?tag=' + tag, {method:'POST', body: JSON.stringify(body)}).catch(function(){}); }
chrome.runtime.onMessage.addListener(function(msg, sender, sendResponse) { sendResponse({ pong: msg }); });
chrome.runtime.onConnect.addListener(function(port) { port.onMessage.addListener(function(m) { bgReport('alpha-port-bg', m); port.postMessage({ pong: 'port' }); }); });
chrome.storage.onChanged.addListener(function(changes, area) { bgReport('alpha-storage-changed', {area:area, keys:Object.keys(changes)}); });
'@.Replace('__PORT__', "$port"), $utf8)
[IO.File]::WriteAllText((Join-Path $alphaDir 'content.js'), @'
(function(){
  function send(tag, data) { try { fetch('/report?tag=' + tag, {method:'POST', body: JSON.stringify(data)}).catch(function(){}); } catch(e) {} }
  send('alpha-bridge', {
    which: 'alpha', id: chrome.runtime.id, name: chrome.runtime.getManifest().name,
    i18n: chrome.i18n.getMessage('greeting'), mode: chrome.runtime.getManifest().manifest_version,
    apis: {
      storage: !!(chrome.storage && chrome.storage.local && chrome.storage.local.getBytesInUse),
      tabs: !!(chrome.tabs && chrome.tabs.query && chrome.tabs.update),
      action: !!(chrome.action && chrome.action.setBadgeText),
      contextMenus: !!(chrome.contextMenus && chrome.contextMenus.create),
      notifications: !!(chrome.notifications && chrome.notifications.create),
      dnr: !!(chrome.declarativeNetRequest && chrome.declarativeNetRequest.updateDynamicRules),
      connect: !!(chrome.runtime && chrome.runtime.connect),
      permissions: !!(chrome.permissions && chrome.permissions.contains)
    }
  });
  chrome.storage.local.set({ alphaKey: 'alphaValue' }).then(function() {
    return chrome.storage.local.get('alphaKey');
  }).then(function(d) {
    return chrome.storage.local.getBytesInUse('alphaKey').then(function(b) { send('alpha-storage', { data: d, bytes: b }); });
  });
  chrome.tabs.query({}).then(function(tabs) { send('alpha-tabs', { count: tabs.length, firstUrl: tabs[0] && tabs[0].url }); });
  chrome.action.setBadgeText({ text: 'A1' });
  chrome.action.setTitle({ title: 'Alpha Tool' });
  chrome.contextMenus.create({ id: 'alpha-menu', title: 'Alpha 菜单项', contexts: ['page'] });
  chrome.notifications.create('alpha-notice', { title: 'Alpha 通知', message: '来自扩展的真实通知' });
  chrome.permissions.contains({ permissions: ['storage'] }).then(function(ok) { send('alpha-permissions', { storage: ok }); });
  var port = chrome.runtime.connect({ name: 'alpha-port' });
  port.onMessage.addListener(function(m) { send('alpha-port', m); });
  port.postMessage({ hello: 'port' });
  chrome.declarativeNetRequest.updateDynamicRules({
    addRules: [{ id: 101, priority: 1, action: { type: 'block' }, condition: { urlFilter: '||ads.example.test/' } }],
    removeRuleIds: []
  }).then(function(r) { send('alpha-dnr-revoked', { denied: !!(r && r.error) }); });
})();
'@, $utf8)

[IO.File]::WriteAllText((Join-Path $betaDir 'manifest.json'), '{
  "manifest_version": 2, "name": "Beta Test", "version": "1.0",
  "description": "MV2 API probe", "default_locale": "zh-CN",
  "permissions": ["storage","tabs","webRequest"],
  "background": {"scripts": ["bg.js"]},
  "browser_action": {"default_title": "Beta Tool"},
  "content_scripts": [{"matches": ["http://127.0.0.1:__PORT__/*"], "js": ["content.js"]}]
}'.Replace('__PORT__', "$port"), $utf8)
[IO.File]::WriteAllText((Join-Path $betaDir '_locales\zh-CN\messages.json'), '{"greeting":{"message":"Beta 你好"}}', $utf8)
[IO.File]::WriteAllText((Join-Path $betaDir 'bg.js'), 'chrome.runtime.onInstalled.addListener(function() {});', $utf8)
[IO.File]::WriteAllText((Join-Path $betaDir 'content.js'), @'
(function(){
  function send(tag, data) { try { fetch('/report?tag=' + tag, {method:'POST', body: JSON.stringify(data)}).catch(function(){}); } catch(e) {} }
  send('beta-bridge', { which: 'beta', id: chrome.runtime.id, name: chrome.runtime.getManifest().name,
    i18n: chrome.i18n.getMessage('greeting'), mode: chrome.runtime.getManifest().manifest_version });
  chrome.storage.local.set({ betaKey: 'betaValue' }).then(function() { return chrome.storage.local.get('betaKey'); })
    .then(function(d) { send('beta-storage', d); });
})();
'@, $utf8)

$seed = @{
  Homepage = $baseUrl; SearchUrl = 'https://cn.bing.com/search?q='; Theme = 0
  ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $true
  StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true
  PinnedExtensions = @('test-alpha','test-beta'); Shortcuts = @{}
  ExtensionRecords = @(
    @{ Id = 'test-alpha'; Name = 'Alpha Test'; Version = '1.0'; Folder = $alphaDir; Enabled = $true; BuiltIn = $false },
    @{ Id = 'test-beta'; Name = 'Beta Test'; Version = '1.0'; Folder = $betaDir; Enabled = $true; BuiltIn = $false }
  )
}
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 8), $utf8)
$extStorage = Join-Path $data 'extension-storage'
New-Item -ItemType Directory -Force -Path $extStorage | Out-Null
# 预置撤销 Alpha 的 declarativeNetRequest 权限，用于验证详情页撤销后 API 分发确实受限。
[IO.File]::WriteAllText((Join-Path $extStorage 'extension-permissions.json'), '{"test-alpha":["declarativeNetRequest"]}', $utf8)

$serverLog = Join-Path $env:TEMP 'cg-ext-apis-server.log'
if (Test-Path $serverLog) { Remove-Item $serverLog -Force }
$serverJob = Start-Job -ArgumentList $port, $reportPath, $serverLog -ScriptBlock {
  param($p, $out, $slog)
  $utf8NoBom = New-Object Text.UTF8Encoding($false)
  try {
    $l = New-Object System.Net.HttpListener
    $l.Prefixes.Add("http://127.0.0.1:$p/")
    $l.Start()
    [IO.File]::AppendAllText($slog, "LISTENER STARTED`n", $utf8NoBom)
    $deadline = (Get-Date).AddSeconds(40)
    while ((Get-Date) -lt $deadline -and $l.IsListening) {
      try {
        $ctx = $l.GetContext()
        $tag = [Uri]::UnescapeDataString($ctx.Request.QueryString['tag'])
        [IO.File]::AppendAllText($slog, ('REQ ' + $ctx.Request.HttpMethod + ' ' + $ctx.Request.Url + "`n"), $utf8NoBom)
        $ctx.Response.AddHeader('Access-Control-Allow-Origin', '*')
        $ctx.Response.AddHeader('Access-Control-Allow-Methods', 'GET, POST, OPTIONS')
        $ctx.Response.AddHeader('Access-Control-Allow-Headers', '*')
        $ctx.Response.AddHeader('Access-Control-Allow-Private-Network', 'true')
        if ($ctx.Request.HttpMethod -eq 'OPTIONS') {
          $ctx.Response.StatusCode = 204
        } elseif ($ctx.Request.HttpMethod -eq 'POST') {
          $r = New-Object IO.StreamReader($ctx.Request.InputStream, [Text.Encoding]::UTF8)
          $body = $r.ReadToEnd()
          [IO.File]::AppendAllText($out, ('{"tag":"' + $tag + '","data":' + $body + "}`n"), $utf8NoBom)
        } else {
          $html = '<!doctype html><html><head><meta charset="utf-8"><title>CEF Extension API Test</title></head><body><h1>CEF Extension API Test Page</h1><p>Extension bridge probe</p></body></html>'
          $bytes = [Text.Encoding]::UTF8.GetBytes($html)
          $ctx.Response.ContentType = 'text/html; charset=utf-8'
          $ctx.Response.ContentLength64 = $bytes.Length
          $ctx.Response.OutputStream.Write($bytes, 0, $bytes.Length)
        }
        $ctx.Response.Close()
      } catch { [IO.File]::AppendAllText($slog, ('LOOP ERR ' + $_.Exception.Message + "`n"), $utf8NoBom); break }
    }
    $l.Stop(); $l.Close()
  } catch { [IO.File]::AppendAllText($slog, ('START ERR ' + $_.Exception.Message + "`n"), $utf8NoBom) }
}
Start-Sleep -Seconds 2

$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
function Find-InApp($procId, $name, $type) {
  try {
    $cond = New-Object Windows.Automation.AndCondition(
      (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)),
      (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)))
    foreach ($el in $AE::RootElement.FindAll($TS::Descendants, $cond)) {
      try { if ($el.Current.Name -eq $name) { return $el } } catch {}
    }
  } catch {}
  return $null
}

try {
  Remove-Item (Join-Path $data 'running.lock') -Force -ErrorAction SilentlyContinue
  $todayLog = Join-Path $data ('logs\' + (Get-Date -Format 'yyyyMMdd') + '.log')
  $logOffset = if (Test-Path $todayLog) { (Get-Item $todayLog).Length } else { 0 }
  $env:CHAOGUANG_CEF_LOG = '1'
  $proc = Start-Process -FilePath $exe -PassThru
  $win = $null
  for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, (New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id))) } catch {}; if ($win) { break } }
  try { $proc.Refresh(); [UiKeysExt]::SetForegroundWindow([IntPtr]$proc.MainWindowHandle) | Out-Null } catch {}

  $reports = @{}
  $seenBadge = $false; $seenTitle = $false; $seenNotice = $false
  $expectedTags = @('alpha-bridge','beta-bridge','alpha-storage','beta-storage','alpha-tabs','alpha-permissions','alpha-port','alpha-port-bg','alpha-storage-changed','alpha-dnr-revoked')
  for ($i = 0; $i -lt 40; $i++) {
    Start-Sleep -Milliseconds 500
    if (Test-Path $reportPath) {
      foreach ($line in (Get-Content $reportPath -Raw -Encoding UTF8).Split("`n")) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try { $obj = $line.Trim() | ConvertFrom-Json; $reports[$obj.tag] = $obj.data } catch {}
      }
    }
    if (-not $seenBadge)  { $seenBadge  = ((Find-InApp $proc.Id 'A1' $CT::Text) -ne $null) }
    if (-not $seenTitle)  { $seenTitle  = ((Find-InApp $proc.Id 'Alpha Tool' $CT::Button) -ne $null) }
    if (-not $seenNotice) { $seenNotice = ((Find-InApp $proc.Id 'Alpha 通知' $CT::Text) -ne $null) }
    $allTags = ($expectedTags | Where-Object { -not $reports.ContainsKey($_) }).Count -eq 0
    if ($allTags -and $seenBadge -and $seenTitle -and $seenNotice) { break }
  }

  try { $proc.Refresh() } catch {}
  $exitCode = if ($proc.HasExited) { '0x' + ('{0:X8}' -f ($proc.ExitCode -band 0xFFFFFFFF)) } else { 'running' }
  'POLL_EXIT i=' + $i + ' missing=' + (($expectedTags | Where-Object { -not $reports.ContainsKey($_) }) -join ',') + ' badge=' + $seenBadge + ' title=' + $seenTitle + ' notice=' + $seenNotice + ' exited=' + $proc.HasExited + ' code=' + $exitCode
  Check 'window-appears' ($win -ne $null) ''
  $serverText = if (Test-Path $serverLog) { Get-Content $serverLog -Raw } else { '' }
  Check 'test-page-served' ($serverText -like ('*REQ GET ' + $baseUrl + '*')) ''
  Check 'process-stays-alive' (-not $proc.HasExited) ($exitCode)

  $a = $reports['alpha-bridge']; $b = $reports['beta-bridge']
  Check 'alpha-bridge-id' ($a -and $a.id -eq 'test-alpha') ($a.id)
  Check 'alpha-bridge-name' ($a -and $a.name -eq 'Alpha Test') ($a.name)
  Check 'alpha-i18n-locales' ($a -and $a.i18n -eq 'Alpha 你好') ($a.i18n)
  Check 'beta-bridge-id-isolated' ($b -and $b.id -eq 'test-beta') ($b.id)
  Check 'beta-bridge-name-isolated' ($b -and $b.name -eq 'Beta Test') ($b.name)
  Check 'beta-i18n-isolated' ($b -and $b.i18n -eq 'Beta 你好') ($b.i18n)

  $apis = if ($a) { $a.apis } else { $null }
  foreach ($k in @('storage','tabs','action','contextMenus','notifications','dnr','connect','permissions')) {
    Check ("api-$k-present") ($apis -and $apis.$k) ''
  }
  $st = $reports['alpha-storage']
  Check 'storage-get-and-bytes' ($st -and $st.data.alphaKey -eq 'alphaValue' -and $st.bytes -gt 0) ($st | ConvertTo-Json -Compress)
  Check 'beta-storage-isolated' ($reports['beta-storage'] -and $reports['beta-storage'].betaKey -eq 'betaValue') ($reports['beta-storage'] | ConvertTo-Json -Compress)
  Check 'storage-onchanged' ($reports['alpha-storage-changed'] -ne $null) ''
  Check 'tabs-query' ($reports['alpha-tabs'] -and $reports['alpha-tabs'].count -ge 1) ($reports['alpha-tabs'] | ConvertTo-Json -Compress)
  Check 'permissions-contains' ($reports['alpha-permissions'] -and $reports['alpha-permissions'].storage) ''
  Check 'permission-revocation-enforced' ($reports['alpha-dnr-revoked'] -and $reports['alpha-dnr-revoked'].denied) ''
  Check 'runtime-connect' ($reports['alpha-port-bg'] -and $reports['alpha-port-bg'].hello -eq 'port' -and $reports['alpha-port'] -and $reports['alpha-port'].pong -eq 'port') (('bg=' + ($reports['alpha-port-bg'] | ConvertTo-Json -Compress) + ' cs=' + ($reports['alpha-port'] | ConvertTo-Json -Compress)))

  Check 'action-badge-visible' $seenBadge ''
  Check 'action-title-applied' $seenTitle ''
  Check 'notification-shown' $seenNotice ''

  $logText = ''
  if (Test-Path $todayLog) {
    $fs = [IO.File]::Open($todayLog, 'Open', 'Read', 'ReadWrite')
    try {
      if ($fs.Length -gt $logOffset) {
        $fs.Position = $logOffset
        $reader = New-Object IO.StreamReader($fs, [Text.Encoding]::UTF8)
        $logText = $reader.ReadToEnd()
      }
    } finally { $fs.Dispose() }
  }
  Check 'mv3-background-started' ($logText -like '*Alpha Test*MV3*') ''
  Check 'mv2-background-started' ($logText -like '*Beta Test*MV2*') ''
  Check 'no-ext-message-errors' ($logText -notlike '*处理扩展消息失败*') ''
}
finally {
  if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
  Stop-Job $serverJob -ErrorAction SilentlyContinue
  Remove-Job $serverJob -Force -ErrorAction SilentlyContinue
  if (Test-Path $backupPath) { Copy-Item $backupPath $prefsPath -Force }
  if (Test-Path $extRoot) { Remove-Item $extRoot -Recurse -Force -ErrorAction SilentlyContinue }
  $permFile = Join-Path $extStorage 'extension-permissions.json'
  if (Test-Path $permFile) { Remove-Item $permFile -Force -ErrorAction SilentlyContinue }
}

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'
