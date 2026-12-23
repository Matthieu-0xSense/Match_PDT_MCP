<#
Generates code by driving the installed PDT application, as a user would:
open the project, press a button on the Build tab, save, close.

Why the GUI: PDT's headless command line needs a licence feature that normal
licences do not have, and "PDT_x.exe build <hdb>" crashes in PDT 2.12.102 (it
starts the build off the UI thread). Pressing the real button keeps PDT's own
licence, ECU and validation checks in force.

Prints one JSON object on stdout. Controls are found by class name, automation id
and position, never by caption, because PDT's captions are translated.
#>
param(
    [Parameter(Mandatory)][string]$PdtExe,
    [Parameter(Mandatory)][string]$Hdb,
    [ValidateSet('project', 'all_ecus', 'service_files')][string]$Mode = 'project',
    # Add 1 to the version's dev step, and save the project. Without it the version stays.
    [switch]$Increment,
    [int]$TimeoutSec = 300
)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class PdtWin {
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
}
'@
$AE = [System.Windows.Automation.AutomationElement]
$Any = [System.Windows.Automation.Condition]::TrueCondition
$InvokeId = [System.Windows.Automation.InvokePattern]::Pattern
$SelectId = [System.Windows.Automation.SelectionItemPattern]::Pattern
$ToggleId = [System.Windows.Automation.TogglePattern]::Pattern
$LinkClass = 'LightweightBarItemLinkControl'

$clock = [Diagnostics.Stopwatch]::StartNew()
$result = [ordered]@{ status = 'failed'; stage = 'start'; message = ''; dialogs = @(); log_errors = @(); saved = $false }
$proc = $null

function Find-All($root, $prop, $value) {
    $root.FindAll('Descendants', (New-Object System.Windows.Automation.PropertyCondition($prop, $value)))
}
function Get-Main {
    $proc.Refresh()
    if ($proc.HasExited) { throw "PDT exited (code $($proc.ExitCode)); check that it starts and is licensed" }
    if ($proc.MainWindowHandle -eq [IntPtr]::Zero) { return $null }
    $AE::FromHandle($proc.MainWindowHandle)
}
# Message boxes are owned by the main window, PDT's own dialogs may be top level.
function Get-Dialogs($main) {
    $found = @()
    if ($main) { $found += @(Find-All $main $AE::ControlTypeProperty ([System.Windows.Automation.ControlType]::Window)) }
    $byPid = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $proc.Id)
    foreach ($w in $AE::RootElement.FindAll('Children', $byPid)) {
        if ($w.Current.NativeWindowHandle -ne [int]$proc.MainWindowHandle -and
            $w.Current.ClassName -notmatch 'GlowWindow|Splash|Popup|ToolTip' -and $w.Current.Name) { $found += $w }
    }
    $found
}
function Get-DialogText($dialog) {
    $parts = @($dialog.Current.Name) + @($dialog.FindAll('Descendants', $Any) |
        Where-Object { $_.Current.ControlType.ProgrammaticName -match 'Text|Pane|Edit|Document' } |
        ForEach-Object { $_.Current.Name })
    ($parts | Where-Object { $_ } | Select-Object -Unique) -join ' | '
}
function Wait-For([string]$what, [scriptblock]$test) {
    while ($clock.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $r = & $test
        if ($r) { return $r }
        Start-Sleep -Milliseconds 300
    }
    throw "timed out waiting for $what"
}
function Assert-NoDialog {
    $dialogs = @(Get-Dialogs (Get-Main))
    if ($dialogs.Count) {
        $result.dialogs = @($dialogs | ForEach-Object { Get-DialogText $_ })
        throw 'PDT opened a dialog'
    }
}
function Read-NewLog {
    if (-not (Test-Path $logPath)) { return '' }
    $fs = [IO.File]::Open($logPath, 'Open', 'Read', 'ReadWrite')
    try {
        if ($fs.Length -ge $logStart) { [void]$fs.Seek($logStart, 'Begin') }
        (New-Object IO.StreamReader $fs).ReadToEnd()
    } finally { $fs.Dispose() }
}
# The project code group is the one holding the "Build ECU" split button.
# Its buttons are, in order: Build, Build all ECUs, Build ECU, Service files, Validate.
function Get-BuildButtons($main) {
    foreach ($group in (Find-All $main $AE::ClassNameProperty 'RibbonPageGroupControl')) {
        $links = @(Find-All $group $AE::ClassNameProperty $LinkClass)
        if ($links | Where-Object { $_.Current.AutomationId -like 'BarSplitButtonItemLink*' }) { return $links }
    }
}
# PDT does not store "Increment Software Frame Version" in the project: it is on again
# each time a project opens. The switches are, in order: release mode, increment.
function Set-Increment([bool]$on) {
    $item = @(Find-All (Get-Main) $AE::NameProperty 'Hydac.PDT.UI.Compile.Ribbon.BuildSettings.BuildRibbonSettingsViewModel')
    $switches = @($item | ForEach-Object { Find-All $_ $AE::IsTogglePatternAvailableProperty $true })
    if ($switches.Count -ne 2) { throw "expected 2 switches in the code builder settings, found $($switches.Count); nothing was built" }
    $toggle = $switches[1].GetCurrentPattern($ToggleId)
    $wanted = if ($on) { 'On' } else { 'Off' }
    if ("$($toggle.Current.ToggleState)" -ne $wanted) { $toggle.Toggle(); Start-Sleep -Milliseconds 300 }
    if ("$($toggle.Current.ToggleState)" -ne $wanted) { throw "could not switch the version increment $wanted; nothing was built" }
}

try {
    $name = [IO.Path]::GetFileName($Hdb)
    if (Get-Process -Name 'PDT*' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowTitle -like "*$name*" }) {
        throw "$name is already open in PDT; save and close it there first"
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($PdtExe).FileVersion
    $logPath = Join-Path $env:ProgramData "Hydac\PDT\Log\pdt_$version.log"
    $logStart = if (Test-Path $logPath) { (Get-Item $logPath).Length } else { 0 }

    $result.stage = 'open'
    $proc = Start-Process $PdtExe -ArgumentList 'open', "`"$Hdb`"" -WorkingDirectory (Split-Path $PdtExe) -PassThru
    [void](Wait-For 'PDT to load the project' { [void](Get-Main); $proc.MainWindowTitle -like "*$name*" })

    $result.stage = 'find build button'
    # PDT only exposes a ribbon page to automation after a tab change, so visit each tab.
    $button = Wait-For 'the Build tab' {
        Assert-NoDialog
        $main = Get-Main
        foreach ($tab in (Find-All $main $AE::ClassNameProperty 'RibbonPageHeaderControl')) {
            $tab.GetCurrentPattern($SelectId).Select()
            Start-Sleep -Milliseconds 700
            $buttons = Get-BuildButtons $main
            if ($buttons) { return $buttons[@{ project = 0; all_ecus = 1; service_files = 3 }[$Mode]] }
        }
    }
    [void](Wait-For 'the build button to become available (release mode only allows "project")' {
        Assert-NoDialog; $button.Current.IsEnabled })

    if ($Mode -ne 'service_files') {
        $result.stage = 'set version increment'
        Set-Increment $Increment
    }

    $result.stage = 'build'
    # The project build and "all ECUs" buttons are disabled while a build runs. The
    # service files button is not, so always watch the first one.
    $watch = (Get-BuildButtons (Get-Main))[0]
    $button.GetCurrentPattern($InvokeId).Invoke()
    $started = $clock.Elapsed.TotalSeconds
    $ran = $false
    [void](Wait-For 'the build to finish' {
        Assert-NoDialog
        if (-not $watch.Current.IsEnabled) { $script:ran = $true; return $false }
        if (-not $script:ran -and $clock.Elapsed.TotalSeconds - $started -gt 15) { throw 'the build did not start' }
        $script:ran
    })
    Start-Sleep -Milliseconds 500
    Assert-NoDialog
    $result.build_seconds = [Math]::Round($clock.Elapsed.TotalSeconds - $started, 1)
    $result.log_errors = @((Read-NewLog) -split "`r?`n" | Where-Object { $_ -match '^(ERROR|FATAL)' } | Select-Object -First 20)

    if ($Increment -and $Mode -ne 'service_files') {
        $result.stage = 'save'
        $bar = (Find-All (Get-Main) $AE::ClassNameProperty 'RibbonQuickAccessToolbarControl')[0]
        (Find-All $bar $AE::ClassNameProperty $LinkClass)[0].GetCurrentPattern($InvokeId).Invoke()
        [void](Wait-For 'PDT to save' { Assert-NoDialog; (Read-NewLog) -match 'SAVE End OK' })
        $result.saved = $true
    }
    $result.status = 'ok'
    $result.stage = 'done'
} catch {
    $result.message = $_.Exception.Message
} finally {
    # Only ever closes the PDT started above. Anything worth keeping is saved by now,
    # so the "save your project?" question is answered with No.
    if ($proc -and -not $proc.HasExited) {
        try {
            if ($result.status -eq 'ok') {
                [void]$proc.CloseMainWindow()
                $until = $clock.Elapsed.TotalSeconds + 15
                while (-not $proc.HasExited -and $clock.Elapsed.TotalSeconds -lt $until) {
                    foreach ($d in @(Get-Dialogs (Get-Main))) {
                        [void][PdtWin]::PostMessage([IntPtr]$d.Current.NativeWindowHandle, 0x0111, [IntPtr]7, [IntPtr]::Zero) # WM_COMMAND, IDNO
                    }
                    Start-Sleep -Milliseconds 400
                }
            }
        } catch { }
        if (-not $proc.HasExited) { $proc.Kill() }
    }
}
$result.seconds = [Math]::Round($clock.Elapsed.TotalSeconds, 1)
$result | ConvertTo-Json -Depth 4 -Compress
