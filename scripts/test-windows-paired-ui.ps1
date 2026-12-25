if ($env:GITHUB_ACTIONS -ne 'true' -or [string]::IsNullOrEmpty($env:RUNNER_TEMP) -or [string]::IsNullOrEmpty($destination)) { throw 'This helper must be dot-sourced by the disposable Windows installer test.' }
$isolatedPrefix = [IO.Path]::GetFullPath($env:RUNNER_TEMP).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
if (![IO.Path]::GetFullPath($env:LOCALAPPDATA).StartsWith($isolatedPrefix,[StringComparison]::OrdinalIgnoreCase) -or ![IO.Path]::GetFullPath($destination).StartsWith($isolatedPrefix,[StringComparison]::OrdinalIgnoreCase)) { throw 'Refusing to run UI fixtures outside isolated runner directories.' }
# Synthetic offline 0.1.0-style account, with a DPAPI key and RCS1 encrypted
# cursor/private inbox. Never contact a deployed service or use real credentials.
Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
$data = Join-Path $env:LOCALAPPDATA 'RustClipSync'
New-Item -ItemType Directory -Force $data | Out-Null
$server = 'https://127.0.0.1:1/'
$identity = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("$server`0fixture"))).ToLowerInvariant()
$key = [Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
$protected = [Security.Cryptography.ProtectedData]::Protect($key,$null,[Security.Cryptography.DataProtectionScope]::CurrentUser)
[IO.File]::WriteAllBytes("$data/$identity.key.dpapi",$protected)
$device = [Guid]::NewGuid().ToString()
$privateId = [Guid]::NewGuid().ToString()
$body = @{
    server=$server; token=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant(); paired=$true;
    state=@{epoch=[Guid]::NewGuid().ToString();deviceId=$device;cursor=42;pending=$null;queued=$null;discardPending=$false;applying=$null;ack=$null};
    inbox=@{id=$privateId;text=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('UI private fixture'));receivedAt=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()}
}
$clear = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json -Depth 6 -Compress))
$nonce = [Security.Cryptography.RandomNumberGenerator]::GetBytes(12)
$cipher = [byte[]]::new($clear.Length); $tag = [byte[]]::new(16)
$crypto = [Security.Cryptography.AesGcm]::new($key,16)
$crypto.Encrypt($nonce,$clear,$cipher,$tag,[Text.Encoding]::ASCII.GetBytes('RCS1')); $crypto.Dispose()
[IO.File]::WriteAllBytes("$data/$identity.state",([Text.Encoding]::ASCII.GetBytes('RCS1') + $nonce + $cipher + $tag + [byte[]]@(10)))
$historyEntries = @(0..24 | ForEach-Object { @{id=[Guid]::NewGuid().ToString();text=('runtime history fixture {0:D4} 中文' -f $_);direction='download';timestamp=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()-$_;favorite=$false} })
$historyClear = [Text.Encoding]::UTF8.GetBytes((@{entries=$historyEntries} | ConvertTo-Json -Depth 6 -Compress))
$historyKey = [Security.Cryptography.SHA256]::HashData($key + [Text.Encoding]::UTF8.GetBytes('RustClipSync history'))
$nonce = [Security.Cryptography.RandomNumberGenerator]::GetBytes(12)
$cipher = [byte[]]::new($historyClear.Length); $tag = [byte[]]::new(16)
$crypto = [Security.Cryptography.AesGcm]::new($historyKey,16)
$crypto.Encrypt($nonce,$historyClear,$cipher,$tag,[Text.Encoding]::ASCII.GetBytes('RCH1')); $crypto.Dispose()
[IO.File]::WriteAllBytes("$data/$identity.history",([Text.Encoding]::ASCII.GetBytes('RCH1') + $nonce + $cipher + $tag))
@{server=$server;user='fixture';direction='both';paused=$true} | ConvertTo-Json | Set-Content "$data/config.json" -Encoding utf8
$env:NO_PROXY = '127.0.0.1,localhost'
$ui = Start-Process "$destination/RustClipSync.exe" -PassThru
$end = (Get-Date).AddSeconds(30)
do { Start-Sleep -Milliseconds 250; $ui.Refresh() } while ($ui.MainWindowHandle -eq 0 -and !$ui.HasExited -and (Get-Date) -lt $end)
if ($ui.HasExited -or $ui.MainWindowHandle -eq 0) { throw 'Reopened paired WinUI did not start' }
$script:window = [System.Windows.Automation.AutomationElement]::FromHandle($ui.MainWindowHandle)
# This fixture deliberately has no reachable server. Protocol 3 keeps the local
# pause but cannot confirm its direction until the server acknowledges it.
$end = (Get-Date).AddSeconds(20)
do { $status = Get-Control SyncState; if ($status.Current.Name -eq '方向尚未获服务端确认') { break }; Start-Sleep -Milliseconds 200 } while ((Get-Date) -lt $end)
if ($status.Current.Name -ne '方向尚未获服务端确认') { throw "WinUI did not show the unconfirmed offline direction: $($status.Current.Name)" }
$request = @{id=[Guid]::NewGuid().ToString();ipcVersion=1;method='getStatus';params=@{}} | ConvertTo-Json -Compress
$snapshot = $request | & "$destination/rustclipsync-agent.exe" rpc | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $null -eq $snapshot.result -or $snapshot.result.state -ne 'direction_unconfirmed' -or $snapshot.result.paused -ne $true -or $snapshot.result.config.paused -ne $true -or $snapshot.result.deviceId -ne $device -or $snapshot.result.cursor -ne 42 -or $snapshot.result.inbox.id -ne $privateId) { throw 'Offline direction reporting did not preserve the paused device and encrypted local state' }
if ((Get-Control PauseSync).Current.Name -ne '恢复') { throw 'Offline paused UI did not offer resume' }
$all = $script:window.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
foreach ($element in $all) { if ($element.Current.Name -like '*UI private fixture*') { throw 'Private inbox plaintext leaked into UI automation' } }
Start-Sleep -Seconds 2 # let the compositor finish the reopened window's first frames
Save-Screen 'paired-home-dark'
# Appearance JSON from the preceding process must still be selected after reopen.
Invoke-Control NavAppearance
$selected = (Get-Control ThemeChoice).GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
if ($selected.Count -ne 1 -or $selected[0].Current.Name -ne '深色') { throw 'Theme did not survive process exit' }
$selected = (Get-Control FontChoice).GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern).Current.GetSelection()
if ($selected.Count -ne 1 -or $selected[0].Current.Name -ne '大') { throw 'Font size did not survive process exit' }
Invoke-Control NavHome
Invoke-Control PauseSync
$end = (Get-Date).AddSeconds(15)
do { $stored = Get-Content "$data/config.json" -Raw | ConvertFrom-Json; if (!$stored.paused) { break }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $end)
if ($stored.paused) { throw 'WinUI did not resume the actual backend' }
Start-Sleep -Milliseconds 600
Invoke-Control PauseSync
$end = (Get-Date).AddSeconds(15)
do { $stored = Get-Content "$data/config.json" -Raw | ConvertFrom-Json; if ($stored.paused) { break }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $end)
if (!$stored.paused) { throw 'WinUI did not pause the actual backend' }
Invoke-Control OpenSensitiveSettings
$end = (Get-Date).AddSeconds(10)
do {
    $autoSensitive = Get-Control AutoApplySensitive
    if (!$autoSensitive.Current.IsOffscreen) { break }
    Start-Sleep -Milliseconds 100
} while ((Get-Date) -lt $end)
if ($autoSensitive.Current.IsOffscreen) {
    Save-Screen 'failed-sensitive-settings-scroll'
    throw 'Sensitive settings shortcut did not scroll to its target'
}
if ($autoSensitive.Current.IsEnabled -or $autoSensitive.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw 'Sensitive auto-write was not disabled by default for migrated config' }
(Get-Control AllowSensitive).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
if (!(Get-Control AutoApplySensitive).Current.IsEnabled) { throw 'Sensitive auto-write did not follow master toggle' }
$autoSensitive.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
Invoke-Control SaveSyncSettings
$end = (Get-Date).AddSeconds(15)
do { $stored = Get-Content "$data/config.json" -Raw | ConvertFrom-Json; if ($stored.allowSensitive -and $stored.autoApplySensitive) { break }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $end)
if (!$stored.allowSensitive -or !$stored.autoApplySensitive) {
    Save-Screen 'failed-sensitive-settings-save'
    $errors = @(Get-RuntimeEvents | Where-Object kind -eq 'ui-error' | Select-Object -Last 3 | ForEach-Object detail)
    throw "WinUI sensitive auto-write setting did not reach Rust config; recent UI errors: $($errors -join ', ')"
}
Save-Screen 'sensitive-auto-write-settings'
# Preserve the previous inbox without applying it merely because the option changed.
$request = @{id=[Guid]::NewGuid().ToString();ipcVersion=1;method='getStatus';params=@{}} | ConvertTo-Json -Compress
$snapshot = $request | & "$destination/rustclipsync-agent.exe" rpc | ConvertFrom-Json
if ($snapshot.result.cursor -ne 42 -or $snapshot.result.inbox.id -ne $privateId) { throw 'Changing sensitive policy altered an old cursor/inbox' }
(Get-Control AutoApplySensitive).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
(Get-Control AllowSensitive).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
if ((Get-Control AutoApplySensitive).Current.IsEnabled) { throw 'Sensitive auto-write stayed enabled with sensitive sync off' }
Invoke-Control SaveSyncSettings
$end = (Get-Date).AddSeconds(15)
do { $stored = Get-Content "$data/config.json" -Raw | ConvertFrom-Json; if (!$stored.allowSensitive -and !$stored.autoApplySensitive) { break }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $end)
if ($stored.allowSensitive -or $stored.autoApplySensitive) { throw 'Disabling sensitive auto-write was not persisted' }
(Get-Control HistorySettingsSection).GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
Start-Sleep -Milliseconds 300
(Get-Control HistoryEnabled).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
Invoke-Control SaveSyncSettings
$end = (Get-Date).AddSeconds(15)
do { $stored = Get-Content "$data/config.json" -Raw | ConvertFrom-Json; if ($stored.history.enabled) { break }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $end)
if (!$stored.history.enabled -or $stored.history.days -ne 7) { throw 'WinUI settings were not saved by the backend' }
. "$PSScriptRoot/test-windows-sensitive-ui.ps1"
. "$PSScriptRoot/test-windows-shortcuts-ui.ps1"
. "$PSScriptRoot/test-windows-runtime.ps1"
Invoke-Control NavAppearance
Select-Combo ThemeChoice '浅色'
Select-Combo TrayMaterialChoice '纯色'
# Closing the main window leaves the reusable tray menu and one synchronization agent.
$ui.CloseMainWindow() | Out-Null
Wait-ProductWindow 'RustClipSync' $false | Out-Null
$background = @(Get-Process -Name rustclipsync-agent -ErrorAction SilentlyContinue | Where-Object Path -eq (Join-Path $destination 'rustclipsync-agent.exe'))
if ($background.Count -ne 1) { throw 'Closing UI did not preserve exactly one background process' }
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TrayMenuTest
{
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindow(string windowClass, string title);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr GetProp(IntPtr window, string name);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);

    public static uint ScreenColor(int x, int y) {
        var dc = GetDC(IntPtr.Zero);
        try { return GetPixel(dc, x, y); }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    // Sample the solid background beside the label independently of UI Automation.
    public static System.Threading.Tasks.Task<long> WaitForPaint(System.Diagnostics.Stopwatch timer, int x, int y, uint color) {
        return System.Threading.Tasks.Task.Run(() => {
            while (timer.ElapsedMilliseconds < 1000) {
                if (ScreenColor(x, y) == color) return timer.ElapsedMilliseconds;
                System.Threading.Thread.Sleep(2);
            }
            return -1L;
        });
    }
}
'@
$agentWindow = [TrayMenuTest]::FindWindow('RustClipSync.Agent.Window', [NullString]::Value)
$hostWindow = [TrayMenuTest]::FindWindow([NullString]::Value, 'RustClipSync 托盘菜单')
if ($agentWindow -eq [IntPtr]::Zero -or $hostWindow -eq [IntPtr]::Zero -or [TrayMenuTest]::GetProp($hostWindow, 'RustClipSync.TrayMenu.Agent') -ne $agentWindow) {
    throw 'The agent has no initialized tray menu after the main window closed'
}
$trayKeys = New-Object -ComObject WScript.Shell
$query = [System.Windows.Automation.AndCondition]::new(
    [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $ui.Id),
    [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'TrayPause'))
# Reopen after each toggle, including after the final pause. Dismissal is
# immediate even while the offline server is still being notified.
for ($attempt = 0; $attempt -lt 8; $attempt++) {
    $expected = if ($attempt -eq 6) { '暂停同步' } else { '恢复同步' }
    $measurePaint = $attempt -gt 0 -and $menuColor -ne [uint32]::MaxValue -and
        [TrayMenuTest]::ScreenColor($sampleX, $sampleY) -ne $menuColor
    $timer = [Diagnostics.Stopwatch]::StartNew()
    if (![TrayMenuTest]::PostMessage($agentWindow, 0x8001, [UIntPtr]::Zero, [IntPtr]::new(0x007b))) { throw 'Tray activation failed' }
    if ($measurePaint) { $paint = [TrayMenuTest]::WaitForPaint($timer, $sampleX, $sampleY, $menuColor) }
    $menuItem = $null
    do {
        $menuItem = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $query)
        if ($menuItem -and !$menuItem.Current.IsOffscreen) { break }
        Start-Sleep -Milliseconds 10
    } while ($timer.Elapsed.TotalSeconds -lt 5)
    if (!$menuItem -or $menuItem.Current.IsOffscreen) { throw 'Tray menu did not appear' }
    Write-Output "Tray menu callback to UI Automation: $($timer.ElapsedMilliseconds) ms"
    if ($measurePaint) {
        $elapsed = $paint.GetAwaiter().GetResult()
        if ($elapsed -ge 0) { Write-Output "Tray menu callback to solid background: $elapsed ms" }
    }
    if ([TrayMenuTest]::FindWindow([NullString]::Value, 'RustClipSync 托盘菜单') -ne $hostWindow) { throw 'Tray activation recreated the native window' }
    if ($attempt -eq 0) {
        Start-Sleep -Milliseconds 250
        Save-Screen 'tray-light-solid'
        $row = $menuItem.Current.BoundingRectangle
        $sampleX = [int]($row.Right - 8)
        $sampleY = [int]($row.Top + $row.Height / 2)
        $menuColor = [TrayMenuTest]::ScreenColor($sampleX, $sampleY)
    }
    # A visible menu and a completed command are separate conditions. Do not
    # start another command until the previous request has released its pipe.
    while (!$menuItem.Current.IsEnabled -and $timer.Elapsed.TotalSeconds -lt 10) { Start-Sleep -Milliseconds 50 }
    if (!$menuItem.Current.IsEnabled -or $menuItem.Current.Name -ne $expected) { throw "Tray menu did not reach $expected" }
    if ($attempt -ge 6) { Write-Output "Tray command confirmed after reopen: $($timer.ElapsedMilliseconds) ms" }
    if ($attempt -in 5,6) {
        $menuItem.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    } else {
        $trayKeys.SendKeys('{ESC}')
    }
    $deadline = (Get-Date).AddSeconds(8)
    while ([TrayMenuTest]::IsWindowVisible($hostWindow) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 50 }
    if ([TrayMenuTest]::IsWindowVisible($hostWindow)) { throw 'Tray menu did not hide after its action' }
    Start-Sleep -Milliseconds 180
}
[Runtime.InteropServices.Marshal]::FinalReleaseComObject($trayKeys) | Out-Null
Write-Output 'PASS: consecutive tray activations reused the initialized window and showed the current pause state.'
. "$PSScriptRoot/test-windows-shortcuts-background.ps1"
$request = @{id=[Guid]::NewGuid().ToString();ipcVersion=1;method='quit';params=@{}} | ConvertTo-Json -Compress
$request | & "$destination/rustclipsync-agent.exe" rpc | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Explicit background quit failed' }
if (!$background[0].WaitForExit(10000)) { throw 'Background did not stop' }
if (!$ui.WaitForExit(10000) -or $ui.ExitCode -ne 0) { throw 'The tray UI did not exit when the agent stopped' }
if ((Get-Content "$data/config.json" -Raw | ConvertFrom-Json).user -ne 'fixture') { throw 'Pairing account changed unexpectedly' }
Write-Output 'PASS: legacy config migration, real C# to Rust control/settings, private inbox redaction, persistent appearance and UI-independent background lifetime.'
