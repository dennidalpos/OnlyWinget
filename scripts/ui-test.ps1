param(
    [Parameter(Mandatory)]
    [int]$AppPid,
    [string]$OutputDirectory,
    [switch]$CaptureAllRoutes,
    [switch]$NonInteractive,
    [switch]$Fast,
    [switch]$Full
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'support/ScriptHelpers.ps1')
. (Join-Path $PSScriptRoot 'support/UiTestWindowHelpers.ps1')
. (Join-Path $PSScriptRoot 'support/UiTestStateHelpers.ps1')
. (Join-Path $PSScriptRoot 'support/VerificationHelpers.ps1')

function Invoke-UiCli {
    Invoke-CheckedNativeCommand -Command 'winapp' -Arguments $args
}

$isFastMode = -not $Full

$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path (Get-OutputRoot -RepositoryRoot $repoRoot) 'ui-tests'
}

Assert-Command -Name 'winapp'
if ($null -eq (Get-Process -Id $AppPid -ErrorAction SilentlyContinue)) {
    throw "OnlyWinget process not found: $AppPid"
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$results = [System.Collections.Generic.List[object]]::new()
$pass = 0
$fail = 0

function Test-Ui {
    param([string]$Name, [scriptblock]$Action)

    try {
        & $Action
        $appProcess = Get-Process -Id $AppPid -ErrorAction Stop
        if ($appProcess.HasExited) { throw 'Application exited during UI validation.' }

        $script:pass++
        $script:results.Add([pscustomobject]@{ name = $Name; status = 'PASS' })
    }
    catch {
        $script:fail++
        $script:results.Add([pscustomobject]@{ name = $Name; status = 'FAIL'; detail = $_.Exception.Message })
    }
}

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class OnlyWingetUiTestNative {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, bool repaint);
}
'@

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms

function Get-ScrollElement {
    param([string]$AutomationId)

    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty,
        $AutomationId)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Get-ElementsOfType {
    param(
        [System.Windows.Automation.AutomationElement]$Root,
        [System.Windows.Automation.ControlType]$Type,
        [System.Windows.Automation.TreeScope]$Scope = [System.Windows.Automation.TreeScope]::Descendants
    )

    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ControlTypeProperty,
        $Type)
    return @($Root.FindAll($Scope, $condition))
}

# The table control and the list inside it share the same AutomationId; the list holds the header and the rows.
function Get-PresetTableList {
    $table = Get-ScrollElement -AutomationId 'PresetPackageList'
    if ($null -eq $table) { throw 'Preset table not found through UI Automation.' }
    if ($table.Current.ControlType -eq [System.Windows.Automation.ControlType]::List) { return $table }
    $lists = @(Get-ElementsOfType -Root $table -Type ([System.Windows.Automation.ControlType]::List))
    if ($lists.Count -ne 1) { throw "Expected one list inside the preset table, found $($lists.Count)." }
    return $lists[0]
}

function Wait-UiCondition {
    param([scriptblock]$Condition, [string]$FailureMessage, [int]$TimeoutMilliseconds = 3000)

    $lastError = ''
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMilliseconds)
    do {
        if ($null -eq (Get-Process -Id $AppPid -ErrorAction SilentlyContinue)) { throw 'The application closed.' }
        # Elements can disappear while a page is rebuilt: read them again until the time is over.
        try {
            if (& $Condition) { return }
            $lastError = ''
        }
        catch { $lastError = " $($_.Exception.Message)" }
        Start-Sleep -Milliseconds 50
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "$FailureMessage$lastError"
}

function Get-FocusedAppElement {
    $focused = [System.Windows.Automation.AutomationElement]::FocusedElement
    if ($null -eq $focused -or $focused.Current.ProcessId -ne $AppPid) { throw 'Focus is outside the test application.' }
    return $focused
}

function Test-ElementFocused {
    param([System.Windows.Automation.AutomationElement]$Element)
    return [System.Windows.Automation.Automation]::Compare((Get-FocusedAppElement), $Element)
}

function Send-AppKey {
    param([string]$Keys)

    # Keys go to the foreground window: never send them when that is not the test application.
    Get-FocusedAppElement | Out-Null
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
}

# Opens the preset table and focuses the column header that is its Tab stop.
function Initialize-PresetTableHeader {
    Invoke-UiCli ui invoke 'NavPackages' -a $AppPid -q
    Invoke-UiCli ui wait-for 'PresetPackageList' -a $AppPid -t 3000 -q
    $columns = @(Get-ElementsOfType -Root (Get-PresetTableList) -Type ([System.Windows.Automation.ControlType]::Button) -Scope Children)
    if ($columns.Count -lt 2) { throw "Expected at least two column headers in the preset table, found $($columns.Count)." }
    $tabStops = @(0..($columns.Count - 1) | Where-Object { $columns[$_].Current.IsKeyboardFocusable })
    if ($tabStops.Count -ne 1) { throw "Expected one column header as Tab stop, found $($tabStops.Count)." }

    $header = $columns[$tabStops[0]]
    $header.SetFocus()
    Wait-UiCondition { Test-ElementFocused $header } "Column header '$($header.Current.Name)' did not take the focus."
    return [pscustomobject]@{ Columns = $columns; Index = $tabStops[0]; Header = $header }
}

# Reads the row again on every call: changing the selection can recreate it.
function Get-PresetRowState {
    param([string]$CheckBoxName)

    foreach ($row in Get-ElementsOfType -Root (Get-PresetTableList) -Type ([System.Windows.Automation.ControlType]::ListItem)) {
        foreach ($checkBox in Get-ElementsOfType -Root $row -Type ([System.Windows.Automation.ControlType]::CheckBox)) {
            if ($CheckBoxName -and $checkBox.Current.Name -cne $CheckBoxName) { continue }
            $toggle = $checkBox.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            $selection = $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
            return [pscustomobject]@{
                Name = $checkBox.Current.Name
                Toggle = $toggle
                IsChecked = $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On
                IsRowSelected = $selection.Current.IsSelected
            }
        }
    }
    throw 'Row checkbox not found in the preset table.'
}

# Home has the same name in every language, so it is left out.
function Get-NavigationName {
    return @(foreach ($navigationId in @('NavPackages', 'NavUpdates', 'NavSources', 'NavActivity', 'SettingsItem')) {
        $item = Get-ScrollElement -AutomationId $navigationId
        if ($null -eq $item) { throw "Navigation item not found: $navigationId." }
        $item.Current.Name
    })
}

# Opens the language list on the Settings page and returns its items: system, English, Italiano.
function Open-LanguagePicker {
    Invoke-UiCli ui invoke 'SettingsItem' -a $AppPid -q
    Invoke-UiCli ui wait-for 'SettingsLanguagePicker' -a $AppPid -t 5000 -q
    $picker = Get-ScrollElement -AutomationId 'SettingsLanguagePicker'
    $expansion = $picker.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    $expansion.Expand()
    $listItem = [System.Windows.Automation.ControlType]::ListItem
    Wait-UiCondition { @(Get-ElementsOfType -Root $picker -Type $listItem).Count -eq 3 } 'The language list did not show three items.'
    $items = @(foreach ($item in Get-ElementsOfType -Root $picker -Type $listItem) {
        [pscustomobject]@{
            Name = $item.Current.Name
            Selection = $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        }
    })
    return [pscustomobject]@{ Label = $picker.Current.Name; Items = $items; Expansion = $expansion }
}

$windowsRaw = Invoke-UiCli ui list-windows -a $AppPid --json 2>$null
$windowsList = if (-not [string]::IsNullOrWhiteSpace($windowsRaw)) { $windowsRaw | ConvertFrom-Json } else { @() }
$window = @($windowsList) |
    Where-Object { $_ -and $_.PSObject.Properties['processId'] -and $_.processId -eq $AppPid -and $_.className -ne '#32770' } |
    Select-Object -First 1
if ($null -eq $window) {
    throw "OnlyWinget main window not found for PID $AppPid."
}

$hwnd = [IntPtr]::new([int64]$window.hwnd)

Test-Ui 'Navigation shell is accessible' {
    Invoke-UiCli ui wait-for 'RootNavigation' -a $AppPid -t 5000 -q
    foreach ($navigationId in @('NavHome', 'NavPackages', 'NavUpdates', 'NavSources', 'NavActivity', 'SettingsItem')) {
        Invoke-UiCli ui wait-for $navigationId -a $AppPid -t 3000 -q
    }
}

Test-Ui 'Keyboard focus moves through navigation' {
    Invoke-UiCli ui focus 'NavHome' -a $AppPid -q
    $before = [System.Windows.Automation.AutomationElement]::FocusedElement
    if ($null -eq $before -or $before.Current.ProcessId -ne $AppPid) { throw 'Focus is outside the test application.' }
    $beforeId = $before.GetRuntimeId() -join ','
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.SendKeys]::SendWait('{TAB}')
    Start-Sleep -Milliseconds 200
    $after = [System.Windows.Automation.AutomationElement]::FocusedElement
    if ($null -eq $after -or $after.Current.ProcessId -ne $AppPid -or ($after.GetRuntimeId() -join ',') -eq $beforeId) {
        throw 'Tab did not move focus within the test application.'
    }
}

Test-Ui 'Preset table exposes a scroll surface' {
    Invoke-UiCli ui invoke 'NavPackages' -a $AppPid -q
    Invoke-UiCli ui wait-for 'PresetPackageList' -a $AppPid -t 3000 -q
    (Get-PresetTableList).GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern) | Out-Null
}

Test-Ui 'Table header is a single Tab stop' {
    $table = Initialize-PresetTableHeader
    Send-AppKey '{TAB}'
    Wait-UiCondition { -not (Test-ElementFocused $table.Header) } 'Tab did not leave the table header.'
    $focused = Get-FocusedAppElement
    if ($table.Columns | Where-Object { [System.Windows.Automation.Automation]::Compare($_, $focused) }) {
        throw "Tab moved to another column header: '$($focused.Current.Name)'."
    }
    Send-AppKey '+{TAB}'
    Wait-UiCondition { Test-ElementFocused $table.Header } "Shift+Tab did not return to column header '$($table.Header.Current.Name)'."
}

Test-Ui 'Left and Right arrows move between column headers' {
    $table = Initialize-PresetTableHeader
    $isLast = $table.Index -eq $table.Columns.Count - 1
    $next = $table.Columns[$table.Index + $(if ($isLast) { -1 } else { 1 })]
    $forward, $back = if ($isLast) { 'Left', 'Right' } else { 'Right', 'Left' }

    Send-AppKey "{$($forward.ToUpperInvariant())}"
    Wait-UiCondition { Test-ElementFocused $next } "$forward arrow did not move the focus from '$($table.Header.Current.Name)' to '$($next.Current.Name)'."
    Send-AppKey "{$($back.ToUpperInvariant())}"
    Wait-UiCondition { Test-ElementFocused $table.Header } "$back arrow did not move the focus back to '$($table.Header.Current.Name)'."
}

Test-Ui 'Ctrl+arrows resize the focused column' {
    $header = (Initialize-PresetTableHeader).Header
    $original = $header.Current.BoundingRectangle.Width
    try {
        Send-AppKey '^{RIGHT}'
        Wait-UiCondition { $header.Current.BoundingRectangle.Width -gt $original + 1 } 'Ctrl+Right did not widen the focused column.'
        if (-not (Test-ElementFocused $header)) { throw 'Ctrl+Right moved the focus to another element.' }
    }
    finally {
        if ($header.Current.BoundingRectangle.Width -gt $original + 1) {
            Send-AppKey '^{LEFT}'
            Wait-UiCondition { [Math]::Abs($header.Current.BoundingRectangle.Width - $original) -le 1 } 'Ctrl+Left did not restore the width of the focused column.'
        }
    }
}

Test-Ui 'Row checkbox can be changed and restored' {
    Invoke-UiCli ui invoke 'NavPackages' -a $AppPid -q
    Invoke-UiCli ui wait-for 'PresetPackageList' -a $AppPid -t 3000 -q
    if (@(Get-ElementsOfType -Root (Get-PresetTableList) -Type ([System.Windows.Automation.ControlType]::ListItem)).Count -eq 0) {
        throw 'Not run: the active preset has no rows. Start the app with a data folder made by New-UiTestDataRoot.'
    }

    $original = Get-PresetRowState
    try {
        $original.Toggle.Toggle()
        Wait-UiCondition {
            $current = Get-PresetRowState -CheckBoxName $original.Name
            $current.IsChecked -ne $original.IsChecked -and $current.IsRowSelected -ne $original.IsRowSelected
        } "Checkbox '$($original.Name)' did not change together with the selection of its row."
    }
    finally {
        $current = Get-PresetRowState -CheckBoxName $original.Name
        if ($current.IsChecked -ne $original.IsChecked) { $current.Toggle.Toggle() }
        Wait-UiCondition {
            $current = Get-PresetRowState -CheckBoxName $original.Name
            $current.IsChecked -eq $original.IsChecked -and $current.IsRowSelected -eq $original.IsRowSelected
        } "Checkbox '$($original.Name)' was not restored."
    }
}

Test-Ui 'Source toggle can be changed and restored' {
    Invoke-UiCli ui invoke 'NavSources' -a $AppPid -q
    Invoke-UiCli ui wait-for 'SourceEnabledToggle' -a $AppPid -t 10000 -q
    $toggle = Get-ScrollElement -AutomationId 'SourceEnabledToggle'
    $pattern = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $original = $pattern.Current.ToggleState
    try {
        $pattern.Toggle()
        Start-Sleep -Milliseconds 500
        if ($pattern.Current.ToggleState -eq $original) { throw 'Source toggle did not change state.' }
    }
    finally {
        if ($pattern.Current.ToggleState -ne $original) { $pattern.Toggle() }
        Start-Sleep -Milliseconds 500
        if ($pattern.Current.ToggleState -ne $original) { throw 'Source toggle was not restored.' }
    }
}

Test-Ui 'Import picker can be cancelled without mutation' {
    Invoke-UiCli ui invoke 'NavPackages' -a $AppPid -q
    $presetList = Get-ScrollElement -AutomationId 'PresetPackageList'
    $beforeRows = Get-UiTestStateSnapshot -Root $presetList
    $beforePreset = Get-UiTestStateSnapshot -Root (Get-ScrollElement -AutomationId 'PresetSelector')
    $existingWindowsRaw = Invoke-UiCli ui list-windows --json
    $existingHandles = [System.Collections.Generic.HashSet[long]]::new()
    foreach ($existingWindow in @($existingWindowsRaw | ConvertFrom-Json)) {
        $existingHandles.Add([int64]@($existingWindow.hwnd)[0]) | Out-Null
    }
    Invoke-UiCli ui invoke 'ImportPresetBtn' -a $AppPid -q
    Start-Sleep -Seconds 2
    $pickerWindowsRaw = Invoke-UiCli ui list-windows --json
    $pickers = @($pickerWindowsRaw | ConvertFrom-Json |
        Where-Object {
            ($_.PSObject.Properties['title'] -and $_.title -match 'Open|Apri') -or
            ($_.PSObject.Properties['className'] -and $_.className -eq '#32770')
        })

    $closedPicker = $false
    $closedHandles = [System.Collections.Generic.HashSet[long]]::new()
    foreach ($p in $pickers) {
        if ($null -ne $p -and $null -ne $p.hwnd) {
            $hVal = [int64]@($p.hwnd)[0]
            $pHwnd = [IntPtr]::new($hVal)
            if (-not $existingHandles.Contains($hVal) -and
                (Close-UiTestOwnedDialog -WindowHandle $pHwnd -AppWindowHandle $hwnd -AppProcessId $AppPid)) {
                $closedPicker = $true
                $closedHandles.Add($hVal) | Out-Null
            }
        }
    }
    if (-not $closedPicker) { throw 'No new picker owned by the test app was found; no unrelated window was closed.' }
    Start-Sleep -Seconds 2
    $remainingWindows = @(Invoke-UiCli ui list-windows --json | ConvertFrom-Json)
    if ($remainingWindows | Where-Object { $closedHandles.Contains([int64]@($_.hwnd)[0]) }) { throw 'Cancelled picker is still open.' }
    $afterRows = Get-UiTestStateSnapshot -Root (Get-ScrollElement -AutomationId 'PresetPackageList')
    $afterPreset = Get-UiTestStateSnapshot -Root (Get-ScrollElement -AutomationId 'PresetSelector')
    if ($afterRows -cne $beforeRows -or $afterPreset -cne $beforePreset) {
        throw 'Preset rows, checkbox states or selected preset changed after cancelling import.'
    }
}

Test-Ui 'Log viewer opens and closes' {
    Invoke-UiCli ui click 'NavOpenLogs' -a $AppPid -q
    Invoke-UiCli ui wait-for 'LogViewerListView' -a $AppPid -t 3000 -q
    Invoke-UiCli ui invoke 'CloseButton' -a $AppPid -q
    Invoke-UiCli ui wait-for 'LogViewerListView' -a $AppPid --gone -t 3000 -q
}

Test-Ui 'Shared tables and progress controls expose accessibility metadata' {
    $tableXaml = Get-Content -Raw (Join-Path $repoRoot 'src/OnlyWinget/Controls/OnlyWingetTable.xaml')
    $tableCode = Get-Content -Raw (Join-Path $repoRoot 'src/OnlyWinget/Controls/OnlyWingetTable.xaml.cs')
    $presetXaml = Get-Content -Raw (Join-Path $repoRoot 'src/OnlyWinget/Features/Packages/PresetsPage.xaml')
    $updatesXaml = Get-Content -Raw (Join-Path $repoRoot 'src/OnlyWinget/Features/Updates/UpdatesPage.xaml')
    $bannerXaml = Get-Content -Raw (Join-Path $repoRoot 'src/OnlyWinget/DesignSystem/States/StatePresenter.xaml')
    if ($tableXaml -notmatch 'ListView' -or
        $tableCode -notmatch 'AutomationProperties.SetName' -or
        $tableCode -notmatch 'ListViewSelectionMode.None' -or
        $presetXaml -notmatch 'StatePresenter' -or
        $updatesXaml -notmatch 'StatePresenter' -or
        $bannerXaml -notmatch 'AutomationProperties.LiveSetting="Polite"' -or
        $bannerXaml -notmatch 'ProgressBar') {
        throw 'Metadati di accessibilita del progresso incompleti.'
    }
}

foreach ($layout in @(
    @{ Name = 'compact'; Width = 640; Height = 720 },
    @{ Name = 'medium'; Width = 900; Height = 760 },
    @{ Name = 'wide'; Width = 1280; Height = 800 }
)) {
    Test-Ui "Layout $($layout.Name) exposes bounded navigation" {
        if (-not [OnlyWingetUiTestNative]::MoveWindow($hwnd, 80, 80, $layout.Width, $layout.Height, $true)) {
            throw "MoveWindow failed for $($layout.Name)."
        }

        Start-Sleep -Milliseconds 300
        $rootBounds = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd).Current.BoundingRectangle
        $navigationBounds = (Get-ScrollElement -AutomationId 'RootNavigation').Current.BoundingRectangle
        if ($navigationBounds.IsEmpty -or $navigationBounds.Width -le 0 -or $navigationBounds.Height -le 0 -or
            $navigationBounds.Left -lt $rootBounds.Left -or $navigationBounds.Right -gt $rootBounds.Right -or
            $navigationBounds.Top -lt $rootBounds.Top -or $navigationBounds.Bottom -gt $rootBounds.Bottom) {
            throw 'Navigation bounds exceed the resized application window.'
        }
        Invoke-UiCli ui screenshot -a $AppPid -o (Join-Path $OutputDirectory "$($layout.Name).png") -q
    }
}

Test-Ui 'Interactive controls have AutomationId' {
    $inspection = Invoke-UiCli ui inspect -w $window.hwnd --interactive --json 2>$null | ConvertFrom-Json
    $targetHwndHex = "0x{0:X}" -f [int64]$window.hwnd
    $elements = @($inspection.windows | Where-Object { $_.hwnd -eq $window.hwnd -or $_.hwnd -eq $targetHwndHex } | ForEach-Object { $_.elements })
    if ($elements.Count -eq 0) {
        throw 'No interactive elements were returned for the verified application window.'
    }
    $missing = @($elements | Where-Object {
        $_.type -match 'Button|TextBox|ComboBox|CheckBox|ToggleSwitch|NavigationViewItem' -and
        (-not ($_.PSObject.Properties.Name -contains 'name') -or
            $_.name -notmatch 'Minimize|Maximize|Close|System') -and
        (-not ($_.PSObject.Properties.Name -contains 'automationId') -or
            [string]::IsNullOrWhiteSpace($_.automationId))
    })
    if ($missing.Count -gt 0) {
        throw (($missing | ForEach-Object {
            $name = if ($_.PSObject.Properties.Name -contains 'name') { $_.name } else { '<unnamed>' }
            "$($_.type) '$name'"
        }) -join ', ')
    }
}

if ($CaptureAllRoutes) {
    $routeDirectory = Join-Path $OutputDirectory 'routes'
    New-Item -ItemType Directory -Path $routeDirectory -Force | Out-Null
    if (-not [OnlyWingetUiTestNative]::MoveWindow($hwnd, 20, 20, 1800, 950, $true)) {
        throw 'Cannot set up the window for route screenshots.'
    }

    function Save-RouteScreenshot {
        param([string]$Name)
        Start-Sleep -Milliseconds 500
        Invoke-UiCli ui screenshot -a $AppPid -o (Join-Path $routeDirectory "$Name.png") -q
    }

    Invoke-UiCli ui invoke 'NavHome' -a $AppPid -q
    Save-RouteScreenshot '01-home'

    Invoke-UiCli ui invoke 'NavPackages' -a $AppPid -q
    Invoke-UiCli ui invoke 'PackagesPresetTab' -a $AppPid -q
    Save-RouteScreenshot '02-packages-presets'

    Invoke-UiCli ui invoke 'PackagesSearchTab' -a $AppPid -q
    Invoke-UiCli ui focus 'PackageSearchQuery' -a $AppPid -q
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.SendKeys]::SendWait('^a')
    [System.Windows.Forms.SendKeys]::SendWait('vlc{ENTER}')
    Start-Sleep -Seconds 8
    Save-RouteScreenshot '03-packages-search-populated'

    Invoke-UiCli ui invoke 'NavUpdates' -a $AppPid -q
    Invoke-UiCli ui invoke 'UpdatesWingetTab' -a $AppPid -q
    Invoke-UiCli ui click 'CommandRefreshUpdates' -a $AppPid -q
    Invoke-UiCli ui wait-for 'CommandRefreshUpdates' -a $AppPid -p IsEnabled --value True -t 90000 -q
    Save-RouteScreenshot '04-updates-winget-populated'

    Invoke-UiCli ui invoke 'UpdatesWindowsTab' -a $AppPid -q
    Start-Sleep -Seconds 2
    Invoke-UiCli ui click 'CommandScanWindowsUpdates' -a $AppPid -q
    Invoke-UiCli ui wait-for 'CommandScanWindowsUpdates' -a $AppPid -p IsEnabled --value True -t 90000 -q
    Save-RouteScreenshot '05-updates-windows-populated'

    Invoke-UiCli ui invoke 'NavSources' -a $AppPid -q
    Start-Sleep -Seconds 3
    Save-RouteScreenshot '06-sources'

    Invoke-UiCli ui click 'NavActivity' -a $AppPid -q
    Start-Sleep -Seconds 2
    Save-RouteScreenshot '07-activity'

    Invoke-UiCli ui invoke 'SettingsItem' -a $AppPid -q
    Save-RouteScreenshot '08-settings'
}

# Last on purpose: the defect it looks for closes the app, and every other result is already recorded by then.
Test-Ui 'Language can be changed from Settings and restored' {
    # A wide window keeps the navigation items in the UI Automation tree at every display scale.
    if (-not [OnlyWingetUiTestNative]::MoveWindow($hwnd, 20, 20, 1800, 950, $true)) { throw 'MoveWindow failed.' }
    $picker = Open-LanguagePicker
    $originalNames = Get-NavigationName
    $originalIndex = 0..2 | Where-Object { $picker.Items[$_].Selection.Current.IsSelected }
    if ($null -eq $originalIndex) { throw 'No language is selected in Settings.' }
    # The selected item does not tell which language the system option shows; the label of the list does.
    $targetName = if ($picker.Label -eq 'Lingua') { 'English' } else { 'Italiano' }
    $target = $picker.Items | Where-Object Name -EQ $targetName

    $failure = $null
    try {
        $target.Selection.Select()
        Wait-UiCondition -TimeoutMilliseconds 10000 {
            $names = Get-NavigationName
            -not (0..($names.Count - 1) | Where-Object { $names[$_] -eq $originalNames[$_] })
        } "The navigation still shows names of the previous language ($($originalNames -join ', '))."
    }
    catch { $failure = "After selecting ${targetName}: $($_.Exception.Message)" }
    if ($null -eq (Get-Process -Id $AppPid -ErrorAction SilentlyContinue)) {
        throw "$failure The original language ($($picker.Items[$originalIndex].Name)) could not be restored in the data folder."
    }

    try {
        $picker = Open-LanguagePicker
        if ($picker.Items[$originalIndex].Selection.Current.IsSelected) { $picker.Expansion.Collapse() }
        else { $picker.Items[$originalIndex].Selection.Select() }
        Wait-UiCondition -TimeoutMilliseconds 10000 {
            ((Get-NavigationName) -join '|') -ceq ($originalNames -join '|')
        } "The navigation does not show the original names again ($($originalNames -join ', '))."
    }
    catch { $failure = "$failure The original language was not restored: $($_.Exception.Message)".Trim() }
    if ($failure) { throw $failure }
}

$results | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $OutputDirectory 'results.json') -Encoding utf8
if ($isFastMode) {
    if ($fail -eq 0) {
        Write-Host "PASS: $pass UI tests passed." -ForegroundColor Green
    }
    else {
        Write-Host "FAIL: $fail UI tests failed ($pass passed)." -ForegroundColor Red
        foreach ($r in ($results | Where-Object { $_.status -eq 'FAIL' })) {
            Write-Host "FAIL: $($r.name) - $($r.detail)" -ForegroundColor Red
        }
    }
}
else {
    Write-Host "UI test: $pass passed, $fail failed."
}
if ($fail -gt 0) {
    exit 1
}
