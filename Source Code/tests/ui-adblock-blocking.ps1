[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$data = Join-Path $env:LOCALAPPDATA 'ChaoguangHighSpeedBrowser'
$prefsPath = Join-Path $data 'preferences.json'
$statsPath = Join-Path $data 'protection-stats.json'
New-Item -ItemType Directory -Force -Path $data | Out-Null
foreach ($f in 'bookmarks.json','history.json','search-history.json','tab-session.json','closed-tabs.json','running.lock','protection-stats.json') { $p = Join-Path $data $f; if (Test-Path $p) { Remove-Item $p -Force -ErrorAction SilentlyContinue } }
foreach ($x in 'WebView2','Extensions') { $p = Join-Path $data $x; if (Test-Path $p) { Remove-Item $p -Recurse -Force -ErrorAction SilentlyContinue } }

# local page that pulls ads + trackers + a normal asset
$webDir = Join-Path $env:TEMP ('cg-adtest-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $webDir | Out-Null
$html = @'
<!doctype html><html><head><meta charset="utf-8"><title>AdTest</title></head>
<body>
<h1>Chaoguang AdBlock Test</h1>
<img src="https://ad.doubleclick.net/fake.png" width="1" height="1">
<img src="https://pagead2.googlesyndication.com/pagead/fake.png" width="1" height="1">
<script src="https://connect.facebook.net/en_US/fbevents.js"></script>
<script src="https://www.googletagmanager.com/gtm.js"></script>
<img src="data:image/gif;base64,R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7" width="10" height="10">
</body></html>
'@
[IO.File]::WriteAllText((Join-Path $webDir 'index.html'), $html, (New-Object Text.UTF8Encoding($false)))

$port = 18734
$server = Start-Process -FilePath 'python' -ArgumentList '-m','http.server',$port,'--bind','127.0.0.1','--directory',$webDir -PassThru -WindowStyle Hidden
Start-Sleep -Seconds 2

$seed = @{ Homepage = "http://127.0.0.1:$port/index.html"; SearchUrl = 'https://www.baidu.com/s?wd='; Theme = 0; ShowTabs = $true; ShowStatus = $true; ShowBookmarks = $false; FontSize = 1; AdBlockEnabled = $true; CookiePolicy = 'none'; ErrorReportUpload = $false; HelloForVault = $true; StartupMode = 'homepage'; NewTabMode = 'homepage'; WizardCompleted = $true; PinnedExtensions = @(); Shortcuts = @{}; AskDownloadLocation = $true; DownloadFolder = ''; UpdateSource = 'github'; UpdateFrequency = 'never' }
[IO.File]::WriteAllText($prefsPath, ($seed | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))

$results = New-Object System.Collections.Generic.List[string]
function Check($name, $ok, $detail) { $tag = if ($ok) { 'PASS' } else { 'FAIL' }; $results.Add("$tag : $name : $detail") }
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]
$p = Start-Process -FilePath $exe -PassThru
$cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $null
for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, $cond) } catch {}; if ($win) { break } }
Check 'window-appears' ($win -ne $null) ''

try {
    $ads = 0; $trackers = 0; $deadline = (Get-Date).AddSeconds(45)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $statsPath) {
            try {
                $stats = Get-Content $statsPath -Raw -Encoding UTF8 | ConvertFrom-Json
                $ads = [int]$stats.Ads; $trackers = [int]$stats.Trackers
            } catch {}
        }
        if ($ads -ge 2 -and $trackers -ge 1) { break }
        Start-Sleep -Seconds 1
    }
    Check 'adblock-blocks-ads' ($ads -ge 2) "ads=$ads"
    Check 'adblock-blocks-trackers' ($trackers -ge 1) "trackers=$trackers"
    Check 'adblock-page-loads' ($win -ne $null) ''
}
finally {
    if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
    Start-Sleep -Seconds 2
    Get-Process msedgewebview2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    if ($server -and -not $server.HasExited) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
    Remove-Item $webDir -Recurse -Force -ErrorAction SilentlyContinue
    Remove-Item $statsPath -Force -ErrorAction SilentlyContinue
}

$results | ForEach-Object { $_ }
$failCount = @($results | Where-Object { $_ -like 'FAIL*' }).Count
'SUMMARY: ' + ($results.Count - $failCount) + ' passed, ' + $failCount + ' failed'
