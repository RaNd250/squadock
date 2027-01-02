# SPDX-License-Identifier: AGPL-3.0-or-later
param([Parameter(Mandatory=$true)][string]$Executable, [string]$ExpectedVersion, [string]$ScreenshotDirectory, [switch]$SyntheticFixture, [switch]$TestInstalledLoginLaunch)
$ErrorActionPreference = 'Stop'
$summary = [ordered]@{ interactiveUi = 'not-run'; account = 'not-run'; navigation = 'not-run'; tray = 'not-run' }
# Windows service session cannot exercise WinUI window controls. Do not claim a
# UI pass from the headless --self-test. Interactive hosted sessions can run it.
$session = (Get-Process -Id $PID).SessionId
if ($session -eq 0 -or -not [Environment]::UserInteractive) {
    $summary.interactiveUi = 'skipped-no-interactive-session'
    $summary | ConvertTo-Json -Compress
    exit 0
}
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Drawing,System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class SquadDockSmokeWindow {
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, UIntPtr wparam, IntPtr lparam);
  [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
}
'@
function Resize-Window([IntPtr]$Hwnd, [int]$DesiredWidth, [int]$DesiredHeight) {
    $area = [System.Windows.Forms.Screen]::FromHandle($Hwnd).WorkingArea
    $width = [Math]::Min($DesiredWidth, $area.Width - 20)
    $height = [Math]::Min($DesiredHeight, $area.Height - 20)
    if (-not [SquadDockSmokeWindow]::SetWindowPos($Hwnd, [IntPtr]::Zero, $area.Left + 10, $area.Top + 10, $width, $height, 0x0044)) { throw 'Could not resize normal app window' }
    [void][SquadDockSmokeWindow]::SetForegroundWindow($Hwnd)
    Start-Sleep -Milliseconds 500
    Write-Host "Window resized to ${width}x${height}"
}
function Save-Screenshot([IntPtr]$Hwnd, [string]$Name) {
    if (-not $ScreenshotDirectory) { return }
    New-Item -ItemType Directory -Force -Path $ScreenshotDirectory | Out-Null
    $rect = [SquadDockSmokeWindow+Rect]::new()
    if (-not [SquadDockSmokeWindow]::GetWindowRect($Hwnd, [ref]$rect)) { throw 'Could not locate app screenshot bounds' }
    $width = $rect.Right - $rect.Left; $height = $rect.Bottom - $rect.Top
    if ($width -le 0 -or $height -le 0) { throw 'Invalid screenshot bounds' }
    [void][SquadDockSmokeWindow]::SetForegroundWindow($Hwnd)
    Start-Sleep -Milliseconds 300
    $bitmap = [System.Drawing.Bitmap]::new($width, $height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($rect.Left, $rect.Top, 0, 0, [System.Drawing.Size]::new($width, $height))
        $file = Join-Path $ScreenshotDirectory ($Name + '.png')
        $bitmap.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
        Write-Host "Saved app screenshot ${Name}: ${width}x${height}"
    } finally { $graphics.Dispose(); $bitmap.Dispose() }
}
function Wait-Until([scriptblock]$Predicate, [string]$Description, [int]$Seconds = 25) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $answer = & $Predicate
        if ($answer) { return $answer }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "Timed out: $Description"
}
function By-Name($Root, [string]$Name) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty, $Name)
    return $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Visible-Name($Root, [string]$Name) {
    foreach ($element in (By-Name $Root $Name)) {
        try { if (-not $element.Current.IsOffscreen) { return $element } } catch { }
    }
    return $null
}
function Scroll-Party([double]$Percent) {
    $element = Wait-Until { Visible-Name $root 'Party and friends content' } 'party and friends scroll container'
    $scroll = $element.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
    if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, $Percent); Start-Sleep -Milliseconds 400 }
}
function Invoke-Name($Root, [string]$Name) {
    $button = Wait-Until { Visible-Name $Root $Name } "button $Name"
    if (-not $button.Current.IsEnabled) { throw "Button disabled: $Name" }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Select-FixtureFriend($Root, [string]$Prefix) {
    # The explicitly named modal list is different from the behind-dialog
    # friends list. Match names by ASCII fixture prefix (Windows PS 5.1 may
    # decode a UTF-8 no-BOM em dash differently), never by row index.
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $item = Wait-Until {
        foreach ($candidate in $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
            try {
                $names = @($candidate.Current.Name)
                foreach ($child in $candidate.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) { $names += $child.Current.Name }
                if ($names | Where-Object { $_ -like "$Prefix*" }) { return $candidate }
            } catch { }
        }
        return $null
    } "modal fixture list item $Prefix"
    $selection = $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $selection.AddToSelection()
    Write-Host "Selected synthetic friend $Prefix"
}
function Select-Chat($Root, [string]$Name) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
    $item = Wait-Until {
        foreach ($candidate in $Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
            try {
                if ($candidate.Current.IsOffscreen -or -not $candidate.Current.IsEnabled) { continue }
                if ($candidate.Current.Name -eq $Name -or (By-Name $candidate $Name).Count -gt 0) { return $candidate }
            } catch { }
        }
        return $null
    } "chat list item $Name"
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
}
function Select-Nav($Root, [string]$Name) {
    foreach ($element in (By-Name $Root $Name)) {
        try {
            $selection = $null
            if ($element.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$selection)) {
                $selection.Select(); return
            }
            $invoke = $null
            if ($element.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$invoke)) {
                $invoke.Invoke(); return
            }
        } catch { }
    }
    throw "No accessible navigation action: $Name"
}
$process = Start-Process -FilePath $Executable -PassThru
try {
    $hwnd = Wait-Until {
        $process.Refresh()
        if ($process.HasExited) { throw "Normal WinUI executable exited during startup: $($process.ExitCode)" }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) { return $process.MainWindowHandle }
        return $null
    } 'normal WinUI main window appeared' 40
    $initial = [SquadDockSmokeWindow+Rect]::new()
    if (-not [SquadDockSmokeWindow]::GetWindowRect($hwnd,[ref]$initial)) { throw 'No initial window bounds' }
    Write-Host ('Startup window: {0}x{1}' -f ($initial.Right-$initial.Left),($initial.Bottom-$initial.Top))
    if (($initial.Right-$initial.Left) -gt [System.Windows.Forms.Screen]::FromHandle($hwnd).WorkingArea.Width) { throw 'Startup window exceeds work area' }
    $root = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
    if ($ExpectedVersion -and -not $root.Current.Name.Contains($ExpectedVersion)) { throw "Visible title lacks canonical version: $($root.Current.Name)" }
    if (-not $root.Current.Name.StartsWith("Squadock ")) { throw "Visible title lacks canonical brand: $($root.Current.Name)" }
    Write-Host "Visible window title: $($root.Current.Name)"
    if ($SyntheticFixture) {
        if (-not $root.Current.Name.Contains('synthetic QA fixture')) { throw 'Fixture smoke must never run the real client.' }
        $null = Wait-Until { Visible-Name $root 'Update available' } 'default startup release notification'
        $null = Wait-Until { Visible-Name $root 'Open release page' } 'explicit metadata-only release link'
        Invoke-Name $root 'Dismiss update notice'
        Write-Host 'PASS: default startup release check and dismissible notification (synthetic only)'

        $null = Wait-Until { Visible-Name $root 'Signed in.' } 'fixture signed-in status'
        $null = Wait-Until { Visible-Name $root 'Signed in as QA You' } 'fixture cached self identity before party entry'
        $null = Wait-Until { Visible-Name $root 'PlayStation profile avatar' } 'real decoded synthetic avatar'
        if (-not $root.Current.Name.Contains('Signed in as QA You')) { throw 'Missing verified identity in title' }
        Save-Screenshot $hwnd '00-compact-default-account'
        Invoke-Name $root 'Sign out'
        $null = Wait-Until { Visible-Name $root 'Not signed in' } 'identity removed after signout'
        if ($root.Current.Name.Contains('Signed in as QA You')) { throw 'Stale identity remained in title' }
        Invoke-Name $root 'Sign in (code)'
        $null = Wait-Until { Visible-Name $root '1. Open approval page' } 'numbered approval step 1'
        $null = Wait-Until { Visible-Name $root '2. Sign in with your PSN account' } 'numbered approval step 2'
        $null = Wait-Until { Visible-Name $root '3. On Device found, press OK' } 'numbered approval step 3'
        Save-Screenshot $hwnd '00a-approval-steps'
        $null = Wait-Until { $root.Current.Name.Contains('Signed in as QA You') } 'identity restored after synthetic approval'
        Resize-Window $hwnd 1180 820
        Select-Nav $root 'Conversation'
        $null = Wait-Until { Visible-Name $root 'Party chats' } 'group section'
        $null = Wait-Until { Visible-Name $root 'Direct Messages' } 'direct section'
        $null = Wait-Until { Visible-Name $root 'QA direct' } 'existing direct conversation auto-loaded'
        $null = Wait-Until { Visible-Name $root 'QA group' } 'existing group conversation auto-loaded'
        Select-Chat $root 'QA direct'
        $null = Wait-Until { Visible-Name $root 'QA received message' } 'selected thread read only'
        $pane = Wait-Until { Visible-Name $root 'Conversation content' } 'conversation scroll container'
        $scroll = $pane.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1,100); Start-Sleep -Milliseconds 400 }
        $input = Wait-Until { Visible-Name $root 'Message' } 'explicit message entry'
        $value = $input.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $value.SetValue('QA explicit send')
        $null = Wait-Until {
            $send = Visible-Name $root 'Send message'
            if ($send -and $send.Current.IsEnabled) { return $send }
        } 'send enabled after asynchronous text-change event'
        Invoke-Name $root 'Send message'
        $null = Wait-Until { By-Name $root 'Message sent.' } 'confirmed synthetic explicit send'
        $value.SetValue('QA failed')
        $null = Wait-Until {
            $send = Visible-Name $root 'Send message'
            if ($send -and $send.Current.IsEnabled) { return $send }
        } 'send enabled after asynchronous text-change event'
        Invoke-Name $root 'Send message'
        $null = Wait-Until { By-Name $root 'Send not confirmed. Refresh before sending again.' } 'honest failed send, no automatic retry'
        Save-Screenshot $hwnd '00b-synthetic-conversation'
        $position = $scroll.Current.VerticalScrollPercent
        Select-Nav $root 'Account & Login'
        Select-Nav $root 'Conversation'
        $null = Wait-Until { By-Name $root 'QA direct' } 'same cached conversation on return'
        $null = Wait-Until { By-Name $root 'QA received message' } 'same cached history on return despite failed refresh'
        $input = Wait-Until { By-Name $root 'Message' } 'draft restored on return'
        $value = @($input)[0].GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        if ($value.Current.Value -ne 'QA failed') { throw 'Unsent draft lost on return to tab' }
        $pane = Wait-Until { Visible-Name $root 'Conversation content' } 'restored conversation pane'
        $scroll = $pane.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable -and $position -ge 0 -and [Math]::Abs($position - $scroll.Current.VerticalScrollPercent) -gt 5) { throw 'Conversation scroll position was not restored' }
        $refresh = Wait-Until { By-Name $root 'Refresh messages' | Where-Object { $_.Current.IsEnabled } } 'refresh after offline cached read'
        @($refresh)[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Until { By-Name $root 'QA reconnected message' } 'reconnect loads new message'
        if (@(By-Name $root 'QA explicit send').Count -ne 1) { throw 'Confirmed send duplicated during reconnect' }
        Resize-Window $hwnd 760 660
        $null = Wait-Until { Visible-Name $root 'Send message' } 'compact composer remains reachable'
        Save-Screenshot $hwnd '00c-conversations-compact'
        Resize-Window $hwnd 600 660
        Save-Screenshot $hwnd '00d-conversations-narrow'
        Resize-Window $hwnd 1180 820
        $pane = Wait-Until { Visible-Name $root 'Conversation content' } 'chat list scroll container'
        $scroll = $pane.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1,0); Start-Sleep -Milliseconds 400 }
        Select-Chat $root 'QA group'
        $null = Wait-Until { By-Name $root 'QA group message' } 'group thread loads independently'
        Select-Chat $root 'QA direct'
        $null = Wait-Until { By-Name $root 'QA reconnected message' } 'direct cached thread restored'
        Write-Host 'PASS: grouped sidebar, cached history and draft survive tab switch/offline, reconnect dedupe, compact/narrow layout'
        Select-Nav $root 'Party & Friends'
        Invoke-Name $root 'Create party'
        $invite = Wait-Until { Visible-Name $root 'Invite friends' } 'fixture invite control'
        $null = Wait-Until { if ($invite.Current.IsEnabled) { return $true } } 'named party and four loaded friends enable invite'
        $null = Wait-Until { Visible-Name $root 'Party ID: 123456' } 'actual fixture legacy status parsed'
        $null = Wait-Until { Visible-Name $root 'Party voice connected.' } 'confirmed live party state'
        if (Visible-Name $root 'No active party.') { throw 'Confirmed party must not display contradictory no-party label.' }
        Select-Nav $root 'Conversation'
        $null = Wait-Until { Visible-Name $root 'Voice party is separate from the selected text chat.' } 'active voice separate from actual group text'
        $null = Wait-Until { Visible-Name $root 'Party controls' } 'voice party controls available from chat'
        Invoke-Name $root 'Party controls'
        $null = Wait-Until { Visible-Name $root 'Party voice connected.' } 'voice persists navigating between chat and party'

        # Voice now lives below Current party. Scroll the actual pane, rather than expecting offscreen controls to be visible.
        Scroll-Party 50
        if (-not (Visible-Name $root 'Enable mic')) { Scroll-Party 30 }
        $null = Wait-Until { Visible-Name $root 'Enable mic' } 'explicit microphone control remains available'
        if (-not (Visible-Name $root 'Party playback volume')) { Scroll-Party 70 }
        $null = Wait-Until { Visible-Name $root 'Party playback volume' } 'party playback volume slider'
        Save-Screenshot $hwnd '05a-synthetic-voice-below-party'
        Scroll-Party 0
        Save-Screenshot $hwnd '05-synthetic-party-friends-wide'
        Resize-Window $hwnd 760 640
        $null = Wait-Until { Visible-Name $root 'Invite friends' } 'fixture narrow party action'
        Save-Screenshot $hwnd '06-synthetic-party-friends-narrow'
        Resize-Window $hwnd 1180 820
        Invoke-Name $root 'Invite friends'
        $null = Wait-Until { Visible-Name $root 'Send invitations' } 'fixture explicit confirmation dialog'
        $choices = Wait-Until { Visible-Name $root 'Invite friend choices' } 'named modal multi-select list'
        Save-Screenshot $hwnd '07a-synthetic-invite-dialog'
        Select-FixtureFriend $choices 'QA Alice'
        Select-FixtureFriend $choices 'QA Ben'
        $send = Wait-Until { Visible-Name $root 'Send 2 invitation(s)' } 'two explicit selections'
        if (-not $send.Current.IsEnabled) { throw 'Fixture send must be enabled after explicit selection' }
        Save-Screenshot $hwnd '07-synthetic-invite-multiple'
        $send.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Until { Visible-Name $root 'Invitations sent to 2 selected friend(s).' } 'fake-only confirmed CSV invite'
        Save-Screenshot $hwnd '08-synthetic-invite-result'
        # Exact accessibility label identifies the clicked friend; never use row order or any generic action.
        $aliceAction = Wait-Until { By-Name $root 'Friend actions for QA Alice' } 'specific QA Alice friend row action'
        if (@($aliceAction).Count -ne 1) { throw 'Expected exactly one QA Alice action.' }
        @($aliceAction)[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $inviteMenu = Wait-Until {
            $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)
            foreach ($item in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition)) {
                if ($item.Current.Name -like 'Invite to current party*' -and -not $item.Current.IsOffscreen) { return $item }
            }
            return $null
        } 'single invite context menu'
        $inviteMenu.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Until { Visible-Name $root 'Invite friend?' } 'single friend confirmation'
        $null = Wait-Until { Visible-Name $root 'Send one invitation to QA Alice for your current party?' } 'confirmed exact friend'
        Invoke-Name $root 'Send invitation'
        $null = Wait-Until { Visible-Name $root 'Invitations sent to 1 selected friend(s).' } 'confirmed fixture one-friend invite'
        Save-Screenshot $hwnd '08a-synthetic-single-invite'

        Invoke-Name $root 'Show overlay'
        $desktop = [System.Windows.Automation.AutomationElement]::RootElement
        $overlay = Wait-Until { Visible-Name $desktop 'Squadock Party' } 'app-owned overlay'
        $overlayHwnd = [IntPtr] $overlay.Current.NativeWindowHandle
        Save-Screenshot $overlayHwnd '09-synthetic-overlay'
        Invoke-Name $root 'Hide overlay'
        Select-Nav $root 'Settings'
        $null = Wait-Until { By-Name $root 'Logs & History' } 'local history section'
        Save-Screenshot $hwnd '10-synthetic-history'
        # Synthetic login-launch preference is deliberately memory-only; never
        # set a real login entry during a fixture run. Compare only the named value.
        $fixtureRunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
        $beforeStartup = (Get-ItemProperty -LiteralPath $fixtureRunKey -Name 'Squadock' -ErrorAction SilentlyContinue).Squadock
        $loginLaunch = Wait-Until { By-Name $root 'Launch Squadock with Windows' } 'login launch preference'
        $loginToggle = @($loginLaunch)[0].GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($loginToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw 'Login launch must default OFF' }
        $loginToggle.Toggle()
        $null = Wait-Until { By-Name $root 'Launch with Windows enabled for this user.' } 'explicit fixture login launch opt-in'
        $afterStartup = (Get-ItemProperty -LiteralPath $fixtureRunKey -Name 'Squadock' -ErrorAction SilentlyContinue).Squadock
        if ($beforeStartup -cne $afterStartup) { throw 'Fixture changed the real startup entry' }
        $loginToggle.Toggle()
        $null = Wait-Until { By-Name $root 'Launch with Windows disabled for this user.' } 'explicit fixture login launch opt-out'
        $afterStartup = (Get-ItemProperty -LiteralPath $fixtureRunKey -Name 'Squadock' -ErrorAction SilentlyContinue).Squadock
        if ($beforeStartup -cne $afterStartup) { throw 'Fixture changed the real startup entry' }
        Write-Host 'PASS: explicit login-launch preference, no real registry changes in fixture'
        # No network in the fixture: exercise the exact user-facing read-only flow.
        $updateCheck = Wait-Until { By-Name $root 'Check for updates' } 'update check button'
        $startup = Wait-Until { By-Name $root 'Check for updates at startup' } 'startup update preference'
        $toggle = @($startup)[0].GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) { throw 'Startup check must default ON' }
        $toggle.Toggle()
        $null = Wait-Until { By-Name $root 'Startup checks disabled.' } 'startup check opt-out'
        $toggle.Toggle()
        $null = Wait-Until { By-Name $root 'Startup checks enabled. No updates will be downloaded.' } 'explicit re-enable startup checks'
        $toggle.Toggle()
        $null = Wait-Until { By-Name $root 'Startup checks disabled.' } 'startup check opt-out'
        @($updateCheck)[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $next = [version]$ExpectedVersion
        $expectedNext = "$($next.Major).$($next.Minor).$($next.Build + 1).0"
        $null = Wait-Until { By-Name $root "Version $expectedNext Beta 1 is available on GitHub. An immutable full ZIP is eligible for explicit download and verification." } 'fixture release status'
        $null = Wait-Until { By-Name $root 'Synthetic QA release notes - no network or app update.' } 'plain fixture release notes'
        $prepare = @(Wait-Until { By-Name $root 'Prepare app update...' } 'fixture ZIP review button')[0]
        if ($prepare.Current.IsEnabled) { throw 'App ZIP preparation must be blocked by an active voice party.' }
        if (By-Name $root 'Show verified ZIP in Explorer') { throw 'ZIP was exposed before any user-approved download.' }
        Select-Nav $root 'Party & Friends'
        Scroll-Party 0
        Invoke-Name $root 'Leave'
        $null = Wait-Until { By-Name $root 'No active party.' } 'fixture party ended before update'
        Select-Nav $root 'Settings'
        $prepare = Wait-Until {
            foreach ($button in (By-Name $root 'Prepare app update...')) { if ($button.Current.IsEnabled) { return $button } }
        } 'affirmative idle ZIP preparation'
        $prepare.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Until { Visible-Name $root 'Download verified application ZIP?' } 'explicit ZIP approval dialog'
        $null = Wait-Until { Visible-Name $root 'Download and verify ZIP' } 'manual download button'
        Invoke-Name $root 'Cancel'
        $null = Wait-Until { By-Name $root 'App update preparation cancelled. No app changes.' } 'explicit cancellation'
        if (By-Name $root 'Show verified ZIP in Explorer') { throw 'ZIP appeared after user cancellation.' }
        Write-Host 'PASS: read-only update check, live party blocks preparation, explicit idle download approval can be cancelled; no network or app changes'
        $debugCheck = Wait-Until { By-Name $root 'Enable debug logging for this session' } 'debug logging opt-in'
        $debugToggle = @($debugCheck)[0].GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($debugToggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw 'Debug logging must default OFF' }
        $debugToggle.Toggle()
        $null = Wait-Until { By-Name $root 'Debug logging is on for this session.' } 'explicit debug consent'
        $debugToggle.Toggle()
        $null = Wait-Until { By-Name $root 'Debug logging is off.' } 'debug opt-out'
        $clearDebug = Wait-Until { By-Name $root 'Clear debug logs' } 'clear diagnostic logs'
        @($clearDebug)[0].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $null = Wait-Until { By-Name $root 'Debug logs cleared. Logging is off.' } 'clear diagnostics confirmation'
        Write-Host 'PASS: local debug opt-in/off and clear'
        $pane = Wait-Until { Visible-Name $root 'Settings content' } 'settings scroll container'
        $scroll = $pane.GetCurrentPattern([System.Windows.Automation.ScrollPattern]::Pattern)
        if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1,100); Start-Sleep -Milliseconds 400 }
        $null = Wait-Until { Visible-Name $root 'About & support' } 'optional settings support section'
        if (By-Name $root 'Support page selected: https://buymeacoffee.com/squadock (fixture; not opened).') { throw 'Support link activated without explicit click' }
        $null = Wait-Until { Visible-Name $root 'Support Squadock' } 'explicit optional support button'
        Invoke-Name $root 'Support Squadock'
        $null = Wait-Until { By-Name $root 'Support page selected: https://buymeacoffee.com/squadock (fixture; not opened).' } 'fixed support URL selected only by explicit click'
        Write-Host 'PASS: optional support link selection, no browser or network in the fixture'


        Write-Host 'PASS: synthetic-only legacy status, named party, friends, two explicit selections and confirmed fake invite'
        $summary.interactiveUi = 'passed-synthetic-fixture-only'
        $summary | ConvertTo-Json -Compress
        return
    }
    $start = Wait-Until { Visible-Name $root 'Sign in (code)' } 'default Account & Login approval control'
    if (-not $start.Current.IsEnabled) { throw 'Existing native bridge approval control is disabled on normal startup' }
    $null = Wait-Until { Visible-Name $root 'Signed out.' } 'native bridge signed-out state'
    Save-Screenshot $hwnd '01-account-login'
    $summary.account = 'default-account-page-signed-out'
    Write-Host 'PASS: normal app default Account & Login, native bridge signed out, approval button enabled'
    Select-Nav $root 'Party & Friends'
    $null = Wait-Until { Visible-Name $root 'Create party' } 'party and friends page'
    Save-Screenshot $hwnd '02-party-friends-wide'
    Resize-Window $hwnd 760 640
    $null = Wait-Until { Visible-Name $root 'Create party' } 'party and friends narrow width'
    Save-Screenshot $hwnd '03-party-friends-narrow'
    Resize-Window $hwnd 1180 820
    Select-Nav $root 'Settings'
    $null = Wait-Until { Visible-Name $root 'Test microphone' } 'settings and local audio page'
    Save-Screenshot $hwnd '04-settings'
    if ($TestInstalledLoginLaunch) {
        $expectedExe = Join-Path $env:ProgramFiles 'Squadock\Squadock.Windows.exe'
        if ($env:GITHUB_ACTIONS -ne 'true' -or $Executable -ine $expectedExe -or $SyntheticFixture) { throw 'Installed login launch test requires disposable GitHub runner and exact installed executable' }
        $login = @(Wait-Until { By-Name $root 'Launch Squadock with Windows' } 'installed login launch control')[0]
        if (-not $login.Current.IsEnabled) {
            $null = Wait-Until { By-Name $root 'Available only in the registered Program Files install running as a normal user.' } 'safe refusal with elevated runner token'
            Write-Host 'PASS: login launch unavailable in elevated/unverified installed context; positive registry smoke requires a normal-user runner'
        } else {
            $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
            $expectedCommand = '"' + $expectedExe + '" --windows-startup'
            if ((Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).PSObject.Properties.Name -contains 'Squadock') { throw 'Disposable smoke requires no existing Squadock startup entry' }
            $toggle = $login.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if ($toggle.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::Off) { throw 'Installed login launch must default OFF' }
            try {
                $toggle.Toggle()
                $null = Wait-Until { By-Name $root 'Launch with Windows enabled for this user.' } 'installed explicit opt-in'
                if ((Get-ItemProperty -LiteralPath $key -Name 'Squadock').Squadock -cne $expectedCommand) { throw 'Wrong installed startup command' }
                $duplicate = Start-Process -FilePath $Executable -ArgumentList '--windows-startup' -PassThru
                if (!$duplicate.WaitForExit(15000)) { Stop-Process -Id $duplicate.Id -Force -ErrorAction SilentlyContinue; throw 'Login launch started a duplicate client' }
                if ($duplicate.ExitCode -ne 4) { throw "Duplicate login launch did not quietly refuse: $($duplicate.ExitCode)" }
                $toggle.Toggle()
                $null = Wait-Until { By-Name $root 'Launch with Windows disabled for this user.' } 'installed explicit opt-out'
                if ((Get-ItemProperty -LiteralPath $key -ErrorAction SilentlyContinue).PSObject.Properties.Name -contains 'Squadock') { throw 'Owned startup entry not removed' }
                Write-Host 'PASS: actual installed normal-user opt-in, exact entry, duplicate refusal and opt-out'
            } finally {
                if ((Get-ItemProperty -LiteralPath $key -Name 'Squadock' -ErrorAction SilentlyContinue).Squadock -ceq $expectedCommand) { Remove-ItemProperty -LiteralPath $key -Name 'Squadock' }
            }
        }
    }
    Select-Nav $root 'Account & Login'
    $null = Wait-Until { Visible-Name $root 'Sign in (code)' } 'return to Account & Login'
    $summary.navigation = 'three-pages-visible'
    Write-Host 'PASS: Party & Friends, Settings, return to Account & Login'
    $explorer = Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session
    if ($explorer) {
        $pattern = $root.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
        $pattern.Close()
        $null = Wait-Until {
            $process.Refresh()
            if ($process.HasExited) { throw 'Close exited instead of hiding with notification icon available' }
            return -not [SquadDockSmokeWindow]::IsWindowVisible($hwnd)
        } 'X-to-tray hides main window'
        Write-Host "PASS: X hides main window and process stays running"
        # Send only the app-owned tray callback; equivalent to notification icon
        # left-click routing and does not inject arbitrary input into other apps.
        if (-not [SquadDockSmokeWindow]::PostMessage($hwnd, 0x8089, [UIntPtr]::new([uint32]1), [IntPtr]::new([int]0x0202))) { throw 'Tray callback could not be posted' }
        $null = Wait-Until { [SquadDockSmokeWindow]::IsWindowVisible($hwnd) } 'tray callback restores window'
        $summary.tray = 'hide-and-app-owned-restore-callback'
        Write-Host 'PASS: tray restore callback reopens main window'
    } else { $summary.tray = 'skipped-no-explorer-shell' }
    $summary.interactiveUi = 'passed'
    $summary | ConvertTo-Json -Compress
} finally {
    $process.Refresh()
    if (-not $process.HasExited) { Stop-Process -Id $process.Id -Force }
}
