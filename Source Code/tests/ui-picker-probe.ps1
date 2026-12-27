[Console]::OutputEncoding = [Text.Encoding]::UTF8
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'bin\Debug\net8.0-windows10.0.19041.0\win-x64\Chaoguang.Desktop.exe'
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]; $CT = [Windows.Automation.ControlType]
function App-Windows($procId) { try { $cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId); return $AE::RootElement.FindAll($TS::Children, $cond) } catch { return @() } }
function Find-InApp($procId, $name, $type) {
    foreach ($w in (App-Windows $procId)) {
        try { $c = New-Object Windows.Automation.AndCondition((New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $type)), (New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name))); $hit = $w.FindFirst($TS::Descendants, $c); if ($hit) { return $hit } } catch {}
    }
    return $null
}
$p = Start-Process -FilePath $exe -PassThru
$cond = New-Object Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $null
for ($i = 0; $i -lt 40; $i++) { Start-Sleep -Milliseconds 500; try { $win = $AE::RootElement.FindFirst($TS::Children, $cond) } catch {}; if ($win) { break } }
Start-Sleep -Seconds 10
$more = Find-InApp $p.Id '更多与设置' $CT::Button
if ($more) { $more.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 800 }
$import = Find-InApp $p.Id '导入 CRX 扩展…' $CT::MenuItem
if ($import) { $import.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
Start-Sleep -Seconds 3

$picker = $null
foreach ($w in (App-Windows $p.Id)) {
    try { $cc = New-Object Windows.Automation.PropertyCondition($AE::ClassNameProperty, '#32770'); $d = $w.FindFirst($TS::Descendants, $cc); if ($d) { $picker = $d; break } } catch {}
}
'picker=' + $(if ($picker) { $picker.Current.Name } else { 'NONE' })
if ($picker) {
    '--- all descendants (type | name | automationId | class | enabled) ---'
    foreach ($el in $picker.FindAll($TS::Descendants, [Windows.Automation.Condition]::TrueCondition)) {
        try { '' + $el.Current.ControlType.ProgrammaticName + ' | ' + $el.Current.Name + ' | ' + $el.Current.AutomationId + ' | ' + $el.Current.ClassName + ' | ' + $el.Current.IsEnabled } catch {}
    }
    '--- edits ---'
    $ec = New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Edit)
    foreach ($e in $picker.FindAll($TS::Descendants, $ec)) {
        try {
            $val = ''
            try { $val = $e.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value } catch {}
            'EDIT name=' + $e.Current.Name + ' id=' + $e.Current.AutomationId + ' class=' + $e.Current.ClassName + ' value=' + $val
        } catch {}
    }
}
if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
Start-Sleep -Seconds 2
Get-Process msedgewebview2 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue