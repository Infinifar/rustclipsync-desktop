if ($env:GITHUB_ACTIONS -ne 'true' -or [string]::IsNullOrEmpty($env:RUNNER_TEMP) -or [string]::IsNullOrEmpty($destination)) { throw 'This helper must be dot-sourced by the disposable Windows installer test.' }
$isolatedPrefix = [IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
if (![IO.Path]::GetFullPath($env:LOCALAPPDATA).StartsWith($isolatedPrefix,[StringComparison]::OrdinalIgnoreCase) -or ![IO.Path]::GetFullPath($destination).StartsWith($isolatedPrefix,[StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to run UI fixtures outside isolated runner directories.' }
# Exercise actual WinUI controls on a disposable runner.
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
function Get-Control([string]$id) {
    $end = (Get-Date).AddSeconds(10)
    do {
        $element = $script:window.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$id))
        if ($element) { return $element }
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $end)
    throw "UI control missing: $id"
}
function Invoke-Control([string]$id) {
    # Configuration can be persisted before a direction request finishes. Wait
    # for the UI operation to complete, rather than clicking its disabled button.
    $end = (Get-Date).AddSeconds(70)
    do {
        $element = Get-Control $id
        if ($element.Current.IsEnabled) { break }
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $end)
    if (!$element.Current.IsEnabled) {
        Save-Screen 'failed-control-disabled'
        throw "UI control remained disabled: $id"
    }
    Write-Output "Invoke UI control: $id [$($element.Current.Name)]"
    $pattern = $null
    try {
        if ($element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern,[ref]$pattern)) { $pattern.Select() }
        elseif ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern,[ref]$pattern)) { $pattern.Invoke() }
        else { throw "UI control cannot be selected: $id" }
    } catch {
        Save-Screen 'failed-control-invoke'
        # Do not repeat an invocation whose side effects may already have run.
        throw "UI invocation failed for ${id}: $($_.Exception.Message)"
    }
    Start-Sleep -Milliseconds 400
}
function Assert-ControlName([string]$id,[string]$expected) {
    $end = (Get-Date).AddSeconds(20)
    do {
        if ((Get-Control $id).Current.Name -eq $expected) { return }
        Start-Sleep -Milliseconds 100
    } while ((Get-Date) -lt $end)
    Save-Screen 'failed-control-text'
    throw "UI control did not reach the expected text: $id"
}
function Select-Combo([string]$id,[string]$label) {
    $combo = Get-Control $id
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Start-Sleep -Milliseconds 250
    $item = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.AndCondition]::new([System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,$label),[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty,[System.Windows.Automation.ControlType]::ListItem)))
    if (!$item) { throw "Combo item missing: $label" }
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Collapse()
    Start-Sleep -Milliseconds 400
}
function Save-Screen([string]$name) {
    $image = New-Object Drawing.Bitmap([ScreenSize]::GetSystemMetrics(0),[ScreenSize]::GetSystemMetrics(1))
    $drawing = [Drawing.Graphics]::FromImage($image)
    $drawing.CopyFromScreen(0,0,0,0,$image.Size)
    $image.Save("$root/dist/installer/$name.png",[Drawing.Imaging.ImageFormat]::Png)
    $drawing.Dispose(); $image.Dispose()
}
function Assert-CenteredNavigation {
    $items = @('NavHome','NavAppearance','NavShortcuts','NavSettings') | ForEach-Object { Get-Control $_ }
    # All four fit at the supported test widths. A hidden/overflowed item is
    # reported separately instead of accepting a misleading partial center.
    foreach ($item in $items) {
        if ($item.Current.IsOffscreen -or $item.Current.BoundingRectangle.Width -le 0) { throw 'Navigation item not visible at test width' }
    }
    $left = ($items | ForEach-Object { $_.Current.BoundingRectangle.Left } | Measure-Object -Minimum).Minimum
    $right = ($items | ForEach-Object { $_.Current.BoundingRectangle.Right } | Measure-Object -Maximum).Maximum
    $bounds = $script:window.Current.BoundingRectangle
    if ([Math]::Abs(($left+$right)/2 - ($bounds.Left+$bounds.Right)/2) -gt 8) { throw 'Top navigation group is not centered' }
}
$script:window = [System.Windows.Automation.AutomationElement]::FromHandle($ui.MainWindowHandle)
function Get-RuntimeEvents {
    if (!(Test-Path $metricsPath)) { return @() }
    @(Get-Content $metricsPath | ForEach-Object { try { $entry = $_ | ConvertFrom-Json; if ($entry.process -eq $ui.Id) { $entry } } catch { } })
}
$created = @(Get-RuntimeEvents | Where-Object kind -eq 'pages')
if (!$created.Count -or $created[0].detail -ne 'home') { throw 'Cold startup created deferred settings or history controls' }
$ui.Refresh()
$script:runtimeUiReport = [ordered]@{ startupPages = $created[0].detail; startupWorkingSetBytes = $ui.WorkingSet64; startupPrivateBytes = $ui.PrivateMemorySize64 }
Invoke-Control NavAppearance
$created = @(Get-RuntimeEvents | Where-Object kind -eq 'pages')
if ($created[-1].detail -ne 'home,appearance') { throw 'Opening Appearance created unrelated settings or history controls' }
Select-Combo ThemeChoice '深色'
Select-Combo FontChoice '大'
Select-Combo TrayMaterialChoice '磨砂玻璃（Windows 11）'
$appearance = Get-Content "$env:LOCALAPPDATA/RustClipSync/appearance.json" -Raw | ConvertFrom-Json
if ($appearance.theme -ne 'dark' -or $appearance.fontSize -ne 18 -or !$appearance.trayAcrylic) { throw 'Appearance choices were not saved' }
Save-Screen 'appearance-dark'
Assert-CenteredNavigation
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TrayWindowTest
{
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string windowClass, string title);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
}
'@
$trayLauncher = Start-Process -FilePath $ui.Path -PassThru -ArgumentList @(
    '--tray-menu', ([ScreenSize]::GetSystemMetrics(0) - 300), ([ScreenSize]::GetSystemMetrics(1) - 65), 'active')
try {
    if (!$trayLauncher.WaitForExit(10000) -or $trayLauncher.ExitCode -ne 0) { throw 'Tray activation did not redirect to the running UI' }
} finally { $trayLauncher.Dispose() }
$trayOpenQuery = [System.Windows.Automation.AndCondition]::new(
    [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ui.Id),
    [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TrayOpen'))
$trayOpen = $null
for ($attempt = 0; $attempt -lt 40; $attempt++) {
    $trayOpen = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $trayOpenQuery)
    if ($trayOpen -and !$trayOpen.Current.IsOffscreen) { break }
    Start-Sleep -Milliseconds 250
}
if (!$trayOpen -or $trayOpen.Current.IsOffscreen) { throw 'Tray menu did not appear' }
Start-Sleep -Milliseconds 250 # The automation tree can precede the first composited frame.
Save-Screen 'tray-dark-acrylic'
$trayHandle = [TrayWindowTest]::FindWindow([NullString]::Value, 'RustClipSync 托盘菜单')
$trayWindow = [Windows.Automation.AutomationElement]::FromHandle($trayHandle)
$trayBounds = $trayWindow.Current.BoundingRectangle
$trayScale = [TrayWindowTest]::GetDpiForWindow($trayHandle) / 96.0
if ($trayWindow.Current.ProcessId -ne $ui.Id -or $trayBounds.Bottom -gt ([ScreenSize]::GetSystemMetrics(1) - 65)) {
    throw "Unexpected tray window owner or position: $trayBounds"
}
$previousBottom = $trayBounds.Top
$firstRowHeight = $trayOpen.Current.BoundingRectangle.Height
foreach ($trayId in @('TrayOpen', 'TrayPause', 'TrayQuit')) {
    $item = $trayWindow.FindFirst([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::AutomationIdProperty, $trayId))
    if (!$item -or $item.Current.IsOffscreen) { throw "Missing tray menu command: $trayId" }
    $row = $item.Current.BoundingRectangle
    Write-Output "$trayId bounds: $row"
    if (!$trayBounds.Contains($row) -or $row.Top -lt $previousBottom -or $row.Height -lt 22 * $trayScale -or
        [Math]::Abs($row.Height - $firstRowHeight) -gt 1) {
        throw "Clipped or overlapping tray command $trayId in $trayBounds at $row"
    }
    $previousBottom = $row.Bottom
}
if ($trayBounds.Bottom - $previousBottom -gt 8 * $trayScale) { throw 'Blank window below tray commands' }
$trayOpen.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Start-Sleep -Milliseconds 400
Write-Output "PASS: one tray window fits all three commands at $trayBounds."
Invoke-Control NavSettings
$startup = Join-Path ([Environment]::GetFolderPath('Startup')) 'RustClipSync.lnk'
if (Test-Path $startup) { throw 'Unexpected existing startup entry in disposable runner' }
$toggle = (Get-Control StartAtLogin).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
$toggle.Toggle(); Start-Sleep -Milliseconds 600
if (!(Test-Path $startup)) { throw 'UI did not create the actual startup shortcut' }
$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut($startup)
if ($link.TargetPath -ne (Join-Path $destination 'rustclipsync-agent.exe') -or $link.Arguments -ne 'autostart') { throw 'Incorrect startup target/arguments' }
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($link) | Out-Null
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell) | Out-Null
Save-Screen 'settings-startup'
$toggle.Toggle(); Start-Sleep -Milliseconds 400
if (Test-Path $startup) { throw 'UI did not remove startup shortcut when disabled' }
Invoke-Control NavHome
if ((Get-Control HomeSensitiveText).Current.Name -notlike '*收件项*') { throw 'Home sensitive inbox has no empty/unavailable state' }
foreach ($id in @('CopyHomeSensitiveText','RevealHomeSensitiveText','DeleteHomeSensitiveText')) {
    if ((Get-Control $id).Current.IsEnabled) { throw "Empty home inbox action was enabled: $id" }
}
if (!(Get-Control OpenSensitiveSettings).Current.IsEnabled) { throw 'Empty inbox does not provide its settings action' }
Save-Screen 'home-dark'
foreach ($id in @('PushNow','PullNow','PauseSync','SyncDirection')) {
    $control = Get-Control $id
    $bounds = $control.Current.BoundingRectangle
    $container = $script:window.Current.BoundingRectangle
    Write-Output "Layout $id : left=$($bounds.Left) right=$($bounds.Right) width=$($bounds.Width) offscreen=$($control.Current.IsOffscreen)"
    if ($bounds.Width -le 0 -or $control.Current.IsOffscreen) { continue }
    if ($bounds.Right -gt ($container.Right-4) -or $bounds.Left -lt ($container.Left+4)) { throw "Control extends beyond the native window: $id" }
}
Save-Screen 'home-dark'
Add-Type @'
using System;using System.Runtime.InteropServices;
public static class ResizeTestWindow { [DllImport("user32.dll")] [return:MarshalAs(UnmanagedType.Bool)] public static extern bool SetWindowPos(IntPtr window,IntPtr after,int x,int y,int width,int height,uint flags); }
'@
$original = $script:window.Current.BoundingRectangle
if (![ResizeTestWindow]::SetWindowPos($ui.MainWindowHandle,[IntPtr]::Zero,0,0,520,700,6)) { throw 'Cannot resize test window' }
Start-Sleep -Milliseconds 600
Assert-CenteredNavigation
foreach ($id in @('PushNow','PullNow','PauseSync')) {
    $bounds = (Get-Control $id).Current.BoundingRectangle
    $container = $script:window.Current.BoundingRectangle
    if ($bounds.Width -gt 0 -and ($bounds.Right -gt ($container.Right-4) -or $bounds.Left -lt ($container.Left+4))) { throw "Narrow layout overflow: $id" }
}
Save-Screen 'home-narrow'
[ResizeTestWindow]::SetWindowPos($ui.MainWindowHandle,[IntPtr]::Zero,0,0,[int]$original.Width,[int]$original.Height,6) | Out-Null
Start-Sleep -Milliseconds 300
Write-Output 'PASS: Home/Appearance/Settings navigation, persistent theme/font and actual startup shortcut toggle.'
