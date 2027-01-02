// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SquadDock.Windows.Controls;
using SquadDock.Core.Models;
using SquadDock.Core.SquadBridge;
using SquadDock.Core.Audio;
using SquadDock.Core.Storage;
using SquadDock.Core.Updates;
using SquadDock.Core.ViewModels;
using SquadDock.Windows.Audio;
using SquadDock.Windows.Desktop;
using Microsoft.UI.Windowing;
using WinRT.Interop;

namespace SquadDock.Windows;

/// <summary>
/// Milestone 2 shell: Account &amp; Login is the default page, Party &amp;
/// Friends is one integrated page (two columns when wide, stacked when
/// narrow), Settings holds the still-disabled Voice &amp; Devices
/// controls and foreground-only existing PlayStation conversations. Every enabled control is bound, by plain code-behind
/// (no x:Bind/Binding: this project cannot be built or previewed on this
/// contributor's machine, so imperative, fully-typed updates are the safer
/// choice over relying on the XAML binding engine's exact behavior), to one
/// of the 3 bridge-backed view models passed in from App.xaml.cs's
/// composition root. A null bridge (see <see cref="App"/>) leaves every
/// bridge-backed control disabled with a clear status, never a crash.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const double TwoColumnWidthThreshold = 720;
    private const int StartupWidthDip = 760, StartupHeightDip = 660;
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    private readonly AccountViewModel _accountViewModel;
    private readonly PartyViewModel _partyViewModel;
    private readonly FriendsViewModel _friendsViewModel;
    private readonly ConversationViewModel _conversationViewModel;
    private readonly IConversationBridge? _conversationBridge;
    private long? _visibleConversationSession;
    private bool _updatingConversationUi;
    private bool _conversationForeground;
    private readonly DispatcherTimer _conversationTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private DateTimeOffset _conversationDue = DateTimeOffset.MinValue, _conversationListDue = DateTimeOffset.MinValue;
    private bool _conversationPolling;
    private IReadOnlyList<PsnConversation>? _shownConversationList;
    private IReadOnlyList<PsnTextMessage>? _shownConversationMessages;
    private IReadOnlyList<FriendInfo>? _shownChatFriends;
    private ConversationKey? _shownThread;
    private double _chatScrollOffset;
    private sealed record ChatRow(PsnConversation Conversation, string Initials, Uri? AvatarUrl, string Preview)
    {
        public string DisplayName => Conversation.DisplayName;
        public override string ToString() => DisplayName;
    }
    private sealed record ChatMessageRow(string SenderLabel, string Initials, Uri? AvatarUrl, string TimeLabel, string DisplayText, HorizontalAlignment BubbleAlignment)
    {
        public int AvatarColumn => BubbleAlignment == HorizontalAlignment.Right ? 2 : 0;
        public Visibility TimeVisibility => string.IsNullOrEmpty(TimeLabel) ? Visibility.Collapsed : Visibility.Visible;
    }
    private readonly WindowsPartyAudio? _audio;
    private readonly PartyPlaybackPolicy _playbackPolicy = new();
    private readonly LocalActionHistory _history;
    private readonly LocalDiagnostics _diagnostics;
    private DiagnosticOutcome? _lastBridgeState, _lastAccountState, _lastPartyState;
    private readonly UpdatePreference _updatePreference;
    private readonly LoginLaunchRegistration _loginLaunch = new();
    private readonly CancellationTokenSource _updateLifetime = new();
    private CancellationTokenSource? _startupCheckCancellation;
    private Uri? _updateReleasePage;
    private readonly string _runningVersion;
    private bool _checkingUpdate, _windowClosed;
    private bool _loginTracked;
    private readonly AccountApprovalNavigation _approvalNavigation = new();
    private bool _speakerStartFailed;
    private bool _wasLive;
    private TrayController? _tray;
    private PartyOverlay? _overlay;
    private bool _reallyClose;
    private readonly ControllerEdge _controllerEdge = new();
    private readonly DispatcherTimer _controllerTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _partyTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _operation, _localAudioTest, _polling;
    private bool _recordConsentOpen, _singleInviteDialogOpen;
    private RecordingPartyScope? _recordingScope;
    private DateTimeOffset _friendsDue = DateTimeOffset.MinValue, _invitesDue = DateTimeOffset.MinValue;
    private readonly DispatcherTimer _approvalTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    internal MainWindow(
        AccountViewModel accountViewModel,
        PartyViewModel partyViewModel,
        FriendsViewModel friendsViewModel, ConversationViewModel conversationViewModel, IConversationBridge? conversationBridge,
        string? bridgeUnavailableReason, WindowsPartyAudio? audio)
    {
        InitializeComponent();
        _accountViewModel = accountViewModel;
        _partyViewModel = partyViewModel;
        _friendsViewModel = friendsViewModel;
        _conversationViewModel = conversationViewModel;
        _conversationBridge = conversationBridge;
        _audio = audio;
#if SQUADDOCK_QA_FIXTURE
        _history = new LocalActionHistory(Path.Combine(Path.GetTempPath(), "SquadDock-fixture-" + Guid.NewGuid().ToString("N") + ".json"));
        _diagnostics = new LocalDiagnostics(Path.Combine(Path.GetTempPath(), "SquadDock-fixture-diagnostics-" + Guid.NewGuid().ToString("N")));
#else
        var localData = LocalDataPaths.Prepare(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        _history = new LocalActionHistory(localData.History);
        _diagnostics = new LocalDiagnostics(localData.Diagnostics);
        if (localData.ReviewLegacy)
        {
            LocalDataMigrationStatus.Text = localData.StorageDisabled
                ? "Local storage is unavailable or unsafe. History is session-only, diagnostics and startup update preference are disabled. Existing data was preserved."
                : "Some previous local data could not be moved safely. It remains in the previous SquadDock folder; nothing was overwritten.";
            LocalDataMigrationStatus.Visibility = Visibility.Visible;
        }
#endif
        RefreshHistoryUi();
#if SQUADDOCK_QA_FIXTURE
        _updatePreference = new UpdatePreference(Path.Combine(Path.GetTempPath(), "SquadDock-fixture-" + Guid.NewGuid().ToString("N") + ".update"));
#else
        _updatePreference = new UpdatePreference(localData.UpdatePreference);
#endif
        StartupUpdatesCheck.IsChecked = _updatePreference.Enabled;
        RefreshWindowsLoginLaunchUi();
        MicDeviceBox.ItemsSource = WindowsPartyAudio.Devices(true);
        SpeakerDeviceBox.ItemsSource = WindowsPartyAudio.Devices(false);
        MicDeviceBox.SelectedIndex = SpeakerDeviceBox.SelectedIndex = 0;

        string version = typeof(MainWindow).Assembly.GetName().Version?.ToString(4) ?? "unknown";
        _runningVersion = version;
        UpdateVersionText.Text = $"Installed version: {version}";
        Title = $"Squadock {version}";
        StatusHeaderTitle.Text = $"Squadock {version}";
#if SQUADDOCK_QA_FIXTURE
        Title += " — synthetic QA fixture";
        StatusHeaderTitle.Text += " — synthetic QA fixture";
#endif

        if (bridgeUnavailableReason is not null)
        {
            BridgeUnavailableBanner.IsOpen = true;
            BridgeUnavailableBanner.Message =
                "The native library could not be opened. Party, friends and sign-out controls stay disabled.";
        }

        ConversationNavItem.Visibility = _conversationViewModel.IsAvailable ? Visibility.Visible : Visibility.Collapsed;

        _accountViewModel.PropertyChanged += (_, _) => UpdateAccountUi();
        _partyViewModel.PropertyChanged += (_, _) => UpdatePartyUi();
        _friendsViewModel.PropertyChanged += (_, _) => UpdateFriendsUi();
        _conversationViewModel.PropertyChanged += (_, _) => {UpdateConversationUi();PublishInteractiveUpdateState();};

        SetCompactStartupSize();
        UpdateAccountUi();
        UpdatePartyUi();
        UpdateFriendsUi();

        Nav.SelectedItem = AccountNavItem;
        _approvalTimer.Tick += async (_, _) => await _accountViewModel.PollQrStateAsync();
        _partyTimer.Tick += async (_, _) => await PartyTickAsync();
        _partyTimer.Start();
        _controllerTimer.Tick += (_, _) => PollController();
        _controllerTimer.Start();
        _conversationTimer.Tick += async (_, _) => await ConversationTickAsync();
        _conversationTimer.Start();
        InitializeInteractiveUpdateUi();
        AppWindow.Closing += (_, e) =>
        {
            if(BlockPortableApplyClose()){e.Cancel=true;return;}
            CancelInteractiveUpdate();
            if (!_reallyClose && _tray?.Available == true)
            {
                StopVoiceRecording();
                if (!_conversationViewModel.IsSending) _conversationViewModel.Cancel();
                e.Cancel = true; AppWindow.Hide();
            }
        };
        Closed += (_, _) =>
        {
            _windowClosed = true;
            CloseInteractiveUpdateUi();
            _conversationViewModel.Dispose();
            AvatarView.ResetCache();
            ConversationInput.Text = string.Empty;
            _updateLifetime.Cancel();
            _diagnostics.SetEnabled(false);
            _audio?.StopRecording();
            _approvalTimer.Stop(); _partyTimer.Stop(); _controllerTimer.Stop(); _conversationTimer.Stop();
            _tray?.Dispose(); _overlay?.Close(); _overlay = null;
#if SQUADDOCK_QA_FIXTURE
            _history.Clear();
            _diagnostics.Clear();
            _updatePreference.TrySet(false);
#endif
        };
        if (_updatePreference.Enabled) DispatcherQueue.TryEnqueue(async () => await CheckUpdatesAsync(startup: true));
    }

    private void SetCompactStartupSize()
    {
        // AppWindow sizes use physical pixels; scale the compact DIP size to the
        // current monitor and cap it to the usable work area. Never maximize.
        try
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            double scale = Math.Max(96u, GetDpiForWindow(WindowNative.GetWindowHandle(this))) / 96.0;
            int width = Math.Min((int)Math.Round(StartupWidthDip * scale), area.Width);
            int height = Math.Min((int)Math.Round(StartupHeightDip * scale), area.Height);
            if (width > 0 && height > 0) AppWindow.Resize(new global::Windows.Graphics.SizeInt32(width, height));
        }
        catch (Exception) { /* Default system size remains a safe fallback. */ }
    }

    private void RefreshWindowsLoginLaunchUi()
    {
        LoginLaunchState state = _loginLaunch.Inspect();
        WindowsLoginLaunchCheck.IsChecked = state == LoginLaunchState.Enabled;
        WindowsLoginLaunchCheck.IsEnabled = state is LoginLaunchState.Enabled or LoginLaunchState.Disabled;
        WindowsLoginLaunchStatus.Text = state switch
        {
            LoginLaunchState.Enabled => "Launch with Windows enabled for this user.",
            LoginLaunchState.Disabled => "Launch with Windows disabled for this user.",
            LoginLaunchState.ForeignEntry => "An existing startup entry differs. Squadock will not replace or remove it.",
            _ => "Available only in the registered Program Files install running as a normal user."
        };
    }

    private void WindowsLoginLaunch_Click(object sender, RoutedEventArgs e)
    {
        bool success = _loginLaunch.TrySet(WindowsLoginLaunchCheck.IsChecked == true);
        RefreshWindowsLoginLaunchUi();
        if (!success) WindowsLoginLaunchStatus.Text = "Could not change the startup entry. Existing data was preserved.";
    }

    private void StartupUpdates_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = StartupUpdatesCheck.IsChecked == true;
        if (!_updatePreference.TrySet(enabled))
        {
            StartupUpdatesCheck.IsChecked = _updatePreference.Enabled;
            UpdateStatusText.Text = "Could not save your startup preference. Try again.";
        }
        else
        {
            if (!enabled)
            {
                _startupCheckCancellation?.Cancel();
                CancelInteractiveUpdate();UpdateNoticeBanner.IsOpen = false;
            }
            UpdateStatusText.Text = enabled ? "Startup checks enabled. No updates will be downloaded." : "Startup checks disabled.";
        }
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) => await CheckUpdatesAsync();

    private async Task CheckUpdatesAsync(bool startup = false)
    {
        if (_checkingUpdate || _interactiveUpdateBusy || _windowClosed || (startup && !_updatePreference.Enabled)) return;
        _checkingUpdate = true;
        ResetVerifiedUpdateNotice();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        if (startup) _startupCheckCancellation = timeout;
        CheckUpdatesButton.IsEnabled = false;
        UpdateReleasePageButton.Visibility = Visibility.Collapsed;
        UpdateNoticeBanner.IsOpen = false;
        _updateReleasePage = null;
        UpdateStatusText.Text = "Checking public Windows releases…";
        DebugWrite(DiagnosticOperation.UpdateCheck, DiagnosticOutcome.Started);
        try
        {
#if SQUADDOCK_QA_FIXTURE
            await Task.Yield();
            var installed = GitHubUpdate.ParseVersion(_runningVersion);
            var next = new Version(installed.Major, installed.Minor, installed.Build + 1, 0);
            var tag=$"v{next}-beta.1";
            var result=new InteractiveReleaseNotice(next,1,tag,123,456,
                $"Squadock-{next}-Windows-x64-UNSIGNED-BETA.zip",1000,new string('a',64),true,
                new Uri($"https://github.com/{GitHubUpdate.Repository}/releases/tag/{tag}"),
                "Synthetic QA release notes - no network or app update.",new string('b',40));
#else
            using var updater=new InteractiveUpdateClient();
            var result=await updater.ProbeAsync(_runningVersion,timeout.Token);
#endif
            if (_windowClosed || (startup && !_updatePreference.Enabled)) return;
            SetVerifiedUpdateNotice(result,startup);
            DebugWrite(DiagnosticOperation.UpdateCheck, DiagnosticOutcome.Succeeded);
        }
        catch (OperationCanceledException) when (_windowClosed || (startup && !_updatePreference.Enabled))
        {
            // Explicit opt-out or window closure cancels the startup request quietly.
        }
        catch (Exception error)
        {
            DebugWrite(DiagnosticOperation.UpdateCheck, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error));
            if (!_windowClosed) UpdateStatusText.Text = "Could not check for updates. Please try again later.";
        }
        finally
        {
            if (startup) _startupCheckCancellation = null;
            _checkingUpdate = false;
            if (!_windowClosed) {CheckUpdatesButton.IsEnabled = true;PublishInteractiveUpdateState();}
        }
    }

    private void DismissUpdateNotice_Click(object sender, RoutedEventArgs e) => UpdateNoticeBanner.IsOpen = false;

    private async void OpenUpdateRelease_Click(object sender, RoutedEventArgs e)
    {
        if (_windowClosed || _updateReleasePage is not Uri uri) return;
#if SQUADDOCK_QA_FIXTURE
        // Never open a real browser or make a network request in the synthetic fixture.
        UpdateStatusText.Text = "Fixture release page selected (not opened).";
        await Task.CompletedTask;
#else
        try
        {
            // The core constructs this URI solely from the canonical repository and
            // validated tag. Only an explicit user click opens the page, never an asset.
            if (!await global::Windows.System.Launcher.LaunchUriAsync(uri) && !_windowClosed)
                UpdateStatusText.Text = "Could not open GitHub. Try again later.";
        }
        catch (Exception)
        {
            if (!_windowClosed) UpdateStatusText.Text = "Could not open GitHub. Try again later.";
        }
#endif
    }

    private async void OpenSupport_Click(object sender, RoutedEventArgs e)
    {
        if (_windowClosed) return;
        // Fixed public URL, no PSN/session data or payment processing in the app.
        var uri = new Uri("https://buymeacoffee.com/squadock");
#if SQUADDOCK_QA_FIXTURE
        SupportStatusText.Text = $"Support page selected: {uri.AbsoluteUri} (fixture; not opened).";
        await Task.CompletedTask;
#else
        try
        {
            if (!await global::Windows.System.Launcher.LaunchUriAsync(uri) && !_windowClosed)
                SupportStatusText.Text = "Could not open support page.";
        }
        catch (Exception)
        {
            if (!_windowClosed) SupportStatusText.Text = "Could not open support page.";
        }
#endif
    }

    public void InitializeTray()
    {
        try
        {
            string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "squaddock.ico");
            if (File.Exists(icon)) AppWindow.SetIcon(icon);
            _tray = new TrayController(WindowNative.GetWindowHandle(this), RestoreFromTray, () => MuteButton_Click(this, null!), ExitFromTray, icon);
        }
        catch (Exception) { _tray = null; }
    }
    private void RestoreFromTray() { AppWindow.Show(); Activate(); PublishInteractiveUpdateState(); }
    private void ExitFromTray() { if(BlockPortableApplyClose())return;CancelInteractiveUpdate();_reallyClose = true; _audio?.SetLive(false); Close(); }
    private void Overlay_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay is not null) { _overlay.Close(); _overlay = null; OverlayButton.Content = "Show overlay"; return; }
        try
        {
            var overlay = new PartyOverlay(() => MuteButton_Click(this, null!));
            _overlay = overlay;
            overlay.Closed += (_, _) => { _overlay = null; OverlayButton.Content = "Show overlay"; };
            overlay.Activate(); OverlayButton.Content = "Hide overlay"; UpdateControls();
        }
        catch (Exception) { _overlay = null; OverlayButton.Content = "Show overlay"; }
    }
    private void PollController()
    {
        if(_portableApplyFinalizing)return;
        try
        {
            bool pressed = global::Windows.Gaming.Input.Gamepad.Gamepads.Any(g => (g.GetCurrentReading().Buttons & global::Windows.Gaming.Input.GamepadButtons.View) != 0);
            bool live = _accountViewModel.IsSignedIn && _partyViewModel.IsLive;
            if (!_controllerEdge.Update(pressed, ControllerToggle.IsChecked == true, live) || _operation) return;
            if (_audio?.Capturing == true) MuteButton_Click(this, null!);
            else if (EnableMicButton.IsEnabled) EnableMicButton_Click(this, null!);
        }
        catch (Exception) { _controllerEdge.Update(false, false, false); }
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is not NavigationViewItem { Tag: string tag })
        {
            return;
        }

        if (tag != "Conversation" && _conversationForeground)
        {
            _chatScrollOffset = ConversationPanel.VerticalOffset;
            if (!_conversationViewModel.IsSending) _conversationViewModel.Cancel();
        }
        _conversationForeground = tag == "Conversation";
        if (_conversationForeground) _conversationDue = DateTimeOffset.MinValue;
        AccountPanel.Visibility = Visibility.Collapsed;
        PartyFriendsPanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        ConversationPanel.Visibility = Visibility.Collapsed;

        UIElement? selected = tag switch
        {
            "Account" => AccountPanel,
            "PartyFriends" => PartyFriendsPanel,
            "Settings" => SettingsPanel,
            "Conversation" when _conversationViewModel.IsAvailable => ConversationPanel,
            _ => null,
        };
        if (selected is not null)
        {
            selected.Visibility = Visibility.Visible;
            UpdateConversationUi();
            if (_conversationForeground)
            {
                DispatcherQueue.TryEnqueue(() => ConversationPanel.ChangeView(null, _chatScrollOffset, null, true));
                _ = ConversationTickAsync();
            }
        }
    }

    private void ConversationPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 620;
        ChatSidebarColumn.Width = wide ? new GridLength(210) : new GridLength(1, GridUnitType.Star);
        ChatTimelineColumn.Width = wide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ChatSecondRow.Height = wide ? new GridLength(0) : GridLength.Auto;
        Grid.SetColumn(ChatTimeline, wide ? 1 : 0);
        Grid.SetRow(ChatTimeline, wide ? 0 : 1);
        UpdateChatTimelineHeight();
    }

    private void UpdateChatTimelineHeight()
    {
        double height = ConversationPanel.ActualHeight;
        if (height <= 0) return;
        // Keep the composer reachable in compact windows while scrolling within the timeline.
        double reserved = ConversationVoiceCard.Visibility == Visibility.Visible ? 385 : 270;
        ConversationMessagesList.MaxHeight = Math.Clamp(height - reserved, 90, 320);
    }

    private void PartyFriendsPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= TwoColumnWidthThreshold;
        if (wide)
        {
            PartyFriendsColumn1.Width = new GridLength(1, GridUnitType.Star);
            PartyFriendsRow1.Height = new GridLength(0);
            Grid.SetColumn(FriendsGroupPanel, 1);
            Grid.SetRow(FriendsGroupPanel, 0);
        }
        else
        {
            PartyFriendsColumn1.Width = new GridLength(0);
            PartyFriendsRow1.Height = GridLength.Auto;
            Grid.SetColumn(FriendsGroupPanel, 0);
            Grid.SetRow(FriendsGroupPanel, 1);
        }
    }

    private async void StartApproval_Click(object sender, RoutedEventArgs e)
    {
        ClearConversation();
        _approvalNavigation.Begin(_accountViewModel.IsSignedIn);
        _loginTracked = true; Log(HistoryAction.Login, HistoryResult.Started);
        await _accountViewModel.StartQrSignInAsync();
        if (!_accountViewModel.IsQrSignInActive && _loginTracked && !_accountViewModel.IsSignedIn)
        { _loginTracked = false; Log(HistoryAction.Login, HistoryResult.Failed); }
    }
    private async void CancelApproval_Click(object sender, RoutedEventArgs e)
    {
        _approvalNavigation.Cancel();
        _loginTracked = false; await _accountViewModel.CancelQrSignInAsync(); Log(HistoryAction.CancelLogin, HistoryResult.Requested);
    }

    private void CopyApprovalCode_Click(object sender, RoutedEventArgs e)
    {
        if (!_accountViewModel.CanOpenQrApprovalUrl || _accountViewModel.QrUserCode is not string code) return;
        try
        {
            var data = new global::Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(code); global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            ApprovalStatusText.Text = "Code copied.";
            DebugWrite(DiagnosticOperation.ApprovalClipboard, DiagnosticOutcome.Succeeded);
        }
        catch (Exception error) { DebugWrite(DiagnosticOperation.ApprovalClipboard, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error)); ApprovalStatusText.Text = "Could not copy code."; }
    }

    private async void OpenApproval_Click(object sender, RoutedEventArgs e)
    {
        Uri? uri = _accountViewModel.QrApprovalUrl;
        if (!_accountViewModel.CanOpenQrApprovalUrl || uri is null) return;
        try
        {
            if (!await global::Windows.System.Launcher.LaunchUriAsync(uri))
            {
                DebugWrite(DiagnosticOperation.ApprovalBrowser, DiagnosticOutcome.Failed, DiagnosticError.OperationRejected);
                ApprovalStatusText.Text = "Could not open your browser.";
            }
            else DebugWrite(DiagnosticOperation.ApprovalBrowser, DiagnosticOutcome.Succeeded);
        }
        catch (Exception error) { DebugWrite(DiagnosticOperation.ApprovalBrowser, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error)); ApprovalStatusText.Text = "Could not open your browser."; }
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        ClearConversation();
        _approvalNavigation.Cancel();
        _playbackPolicy.Cancel(); _audio?.SetLive(false);
        await RunOperation(async () => { await _accountViewModel.SignOutAsync(); Log(HistoryAction.SignOut, HistoryResult.Requested); });
        _friendsViewModel.Clear();
    }

    private async Task EnterPartyAsync(HistoryAction action, Func<Task<bool>> request)
    {
        await RunOperation(async () =>
        {
            bool accepted = await request();
            Log(action, accepted ? HistoryResult.Succeeded : HistoryResult.Failed);
            if (accepted) { _speakerStartFailed = false; _playbackPolicy.Request(DateTimeOffset.UtcNow); }
        });
    }
    private async void JoinButton_Click(object sender, RoutedEventArgs e) =>
        await EnterPartyAsync(HistoryAction.JoinParty, () => _partyViewModel.JoinAsync(PartyIdBox.Text ?? string.Empty, bridgeOnly: true));

    private async void CreateParty_Click(object sender, RoutedEventArgs e) => await EnterPartyAsync(HistoryAction.CreateParty, _partyViewModel.CreateAsync);
    private async void LeaveButton_Click(object sender, RoutedEventArgs e)
    {
        ClearConversation();
        _playbackPolicy.Cancel(); _audio?.SetLive(false);
        await RunOperation(async () => Log(HistoryAction.LeaveParty, await _partyViewModel.LeaveAsync() ? HistoryResult.Succeeded : HistoryResult.Failed));
    }

    private async void EnableMicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_audio is null || !_partyViewModel.IsLive || !_accountViewModel.IsSignedIn) return;
        await RunOperation(async () =>
        {
            if (await _partyViewModel.EnableMicrophoneAsync() && _partyViewModel.IsLive && _accountViewModel.IsSignedIn)
            {
                int device = (MicDeviceBox.SelectedItem as AudioDeviceInfo)?.Id ?? -1;
                bool started = _audio.StartMic(device);
                Log(HistoryAction.Microphone, started ? HistoryResult.On : HistoryResult.Failed);
                if (!started) { await _partyViewModel.MuteAsync(); AudioStatusText.Text = "Microphone could not start."; }
            }
            else Log(HistoryAction.Microphone, HistoryResult.Failed);
        });
    }
    private void Silence_Click(object sender, RoutedEventArgs e) { _audio?.SendTestSilence(); UpdateControls(); }
    private async void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        if(_portableApplyFinalizing){CancelInteractiveUpdate();return;}
        _audio?.StopMic();
        await RunOperation(async () => { await _partyViewModel.MuteAsync(); Log(HistoryAction.MuteMic, HistoryResult.On); });
    }
    private void Speaker_Click(object sender, RoutedEventArgs e)
    {
        if (_audio is null) return;
        _playbackPolicy.Cancel();
        if (_audio.SpeakerOn) { _audio.StopSpeaker(); Log(HistoryAction.Speaker, HistoryResult.Off); }
        else if (_partyViewModel.IsLive)
        {
            bool ok = _audio.StartSpeaker((SpeakerDeviceBox.SelectedItem as AudioDeviceInfo)?.Id ?? -1);
            _speakerStartFailed = !ok; Log(HistoryAction.Speaker, ok ? HistoryResult.On : HistoryResult.Failed);
        }
        UpdateControls();
    }
    private void SpeakerMute_Click(object sender, RoutedEventArgs e)
    {
        _playbackPolicy.Cancel();
        if (_audio is not null) { _audio.ToggleSpeakerMute(); Log(HistoryAction.SpeakerMute, _audio.SpeakerMuted ? HistoryResult.On : HistoryResult.Off); }
        UpdateControls();
    }
    private void PartyVolumeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (sender is Slider slider) slider.Header = $"Party playback volume ({e.NewValue:F0}%)";
        _audio?.SetSpeakerVolume(e.NewValue);
        UpdateControls();
    }
    private bool CanStartVoiceRecording => !_windowClosed && !_reallyClose && AppWindow.IsVisible && _audio?.CanRecord == true && !_operation && !_recordConsentOpen &&
        _accountViewModel.IsSignedIn && _partyViewModel.StatusKnown && _partyViewModel.IsLive &&
        RecordingPartyScope.Create(_partyViewModel.PartyId, _partyViewModel.Members) is not null;
    private async void StartRecording_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartVoiceRecording || _audio is null) return;
        RecordingPartyScope? scope = RecordingPartyScope.Create(_partyViewModel.PartyId, _partyViewModel.Members);
        if (scope is null) return;
        _recordConsentOpen = true; UpdateControls();
        bool confirmed = false;
        try
        {
            var dialog = new ContentDialog { XamlRoot = Nav.XamlRoot, Title = "Record party voice?",
                Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Before recording, tell everyone in this party and obtain their agreement. Recording saves incoming party voice submitted to your active local speaker (before volume adjustment), not your microphone or other system audio. The app saves the file in Windows Documents/Sound recordings and does not upload it. Your Documents folder may sync according to your Windows settings. Recording stops when a reported party or participant change is detected, or playback is muted or ends. Start only if everyone has agreed.", },
                PrimaryButtonText = "Everyone agrees — start recording", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception) { }
        finally { _recordConsentOpen = false; }
        if (confirmed && CanStartVoiceRecording && scope.Matches(_partyViewModel.PartyId, _partyViewModel.Members))
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (_audio.StartRecording(documents, consentConfirmed: true)) _recordingScope = scope;
        }
        UpdateControls();
    }
    private void StopVoiceRecording()
    { _audio?.StopRecording(); _recordingScope = null; UpdateControls(); }
    private void StopRecording_Click(object sender, RoutedEventArgs e) => StopVoiceRecording();
    private void Member_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (sender is FrameworkElement row && row.DataContext is PartyMemberInfo member)
        { ShowMemberActions(row, member); args.Handled = true; }
    }
    private void MemberActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement row && row.DataContext is PartyMemberInfo member) ShowMemberActions(row, member);
    }
    private static void ShowMemberActions(FrameworkElement anchor, PartyMemberInfo member)
    {
        var menu = new MenuFlyout();
        var copy = new MenuFlyoutItem { Text = "Copy PSN online ID", IsEnabled = !string.IsNullOrWhiteSpace(member.OnlineId) };
        copy.Click += (_, _) =>
        {
            try { var data = new global::Windows.ApplicationModel.DataTransfer.DataPackage(); data.SetText(member.OnlineId); global::Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data); }
            catch (Exception) { }
        };
        menu.Items.Add(new MenuFlyoutItem { Text = member.MicStateLabel, IsEnabled = false });
        menu.Items.Add(copy);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(new MenuFlyoutItem { Text = "Individual local mute — unavailable", IsEnabled = false });
        menu.Items.Add(new MenuFlyoutItem { Text = "Individual volume — unavailable", IsEnabled = false });
        menu.ShowAt(anchor);
    }
    private async void MicTest_Click(object sender, RoutedEventArgs e)
    {
        if (_localAudioTest || _audio?.Capturing == true) return;
        _localAudioTest = true; UpdateControls();
        try { var peak = await WindowsPartyAudio.TestMicrophoneAsync((MicDeviceBox.SelectedItem as AudioDeviceInfo)?.Id ?? -1); LocalAudioTestText.Text = $"Local mic peak: {peak:F0}%"; DebugWrite(DiagnosticOperation.MicrophoneTest, DiagnosticOutcome.Succeeded); }
        catch (Exception error) { DebugWrite(DiagnosticOperation.MicrophoneTest, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error)); LocalAudioTestText.Text = "Local mic test failed."; }
        finally { _localAudioTest = false; UpdateControls(); }
    }
    private async void TestTone_Click(object sender, RoutedEventArgs e)
    {
        if (_localAudioTest || _audio?.SpeakerOn == true) return;
        _localAudioTest = true; UpdateControls();
        try { await WindowsPartyAudio.TestToneAsync((SpeakerDeviceBox.SelectedItem as AudioDeviceInfo)?.Id ?? -1); LocalAudioTestText.Text = "Local tone completed."; DebugWrite(DiagnosticOperation.SpeakerTest, DiagnosticOutcome.Succeeded); }
        catch (Exception error) { DebugWrite(DiagnosticOperation.SpeakerTest, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error)); LocalAudioTestText.Text = "Speaker test failed."; }
        finally { _localAudioTest = false; UpdateControls(); }
    }
    private async Task RunOperation(Func<Task> action)
    {
        if (_operation) return;
        _operation = true; UpdateControls();
        DebugWrite(DiagnosticOperation.UiAction, DiagnosticOutcome.Started);
        try { await action(); } catch (Exception error) { DebugWrite(DiagnosticOperation.UiAction, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error)); AudioStatusText.Text = "Action failed."; }
        finally { _operation = false; UpdateControls(); }
    }
    private async Task PartyTickAsync()
    {
        // Background reads must not put every control into the user-action busy state.
        if (_portableApplyFinalizing || _polling || _operation || _accountViewModel.IsQrSignInActive || !_accountViewModel.IsBridgeAvailable) return;
        _polling = true;
        try
        {
            await _accountViewModel.RefreshAsync(); await _partyViewModel.RefreshAsync();
            RecordInteractiveUpdatePoll();
            if (!_accountViewModel.IsSignedIn)
            {
                if (_accountViewModel.StatusMessage == "Signed out." && (_friendsViewModel.Friends.Count > 0 || _friendsViewModel.Invitations.Count > 0)) _friendsViewModel.Clear();
                return;
            }
            var now = DateTimeOffset.UtcNow;
            if (!_operation && now >= _friendsDue) { await _friendsViewModel.RefreshFriendsAsync(); _friendsDue = DateTimeOffset.UtcNow.AddSeconds(30); }
            if (!_operation && now >= _invitesDue) { await _friendsViewModel.RefreshInvitationsAsync(); _invitesDue = DateTimeOffset.UtcNow.AddSeconds(10); }
        }
        catch (Exception error) { DebugWrite(DiagnosticOperation.PartyPoll, DiagnosticOutcome.Failed, LocalDiagnostics.Classify(error)); /* View models surface safe status errors; retry later. */ }
        finally { _polling = false; UpdateControls(); }
    }

    private void Friend_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (sender is FrameworkElement row && row.DataContext is FriendInfo friend)
        { ShowFriendActions(row, friend); args.Handled = true; }
    }
    private void FriendActions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement row && row.DataContext is FriendInfo friend) ShowFriendActions(row, friend);
    }
    private bool CanInviteOneFriend(FriendInfo friend) => !_operation && !_singleInviteDialogOpen && !_recordConsentOpen &&
        _accountViewModel.IsSignedIn && _partyViewModel.CanInvite && _partyViewModel.PartyId is not null &&
        _friendsViewModel.Friends.Any(f => f.AccountId == friend.AccountId);
    private void ShowFriendActions(FrameworkElement anchor, FriendInfo friend)
    {
        var menu = new MenuFlyout();
        var invite = new MenuFlyoutItem { Text = "Invite to current party…", IsEnabled = CanInviteOneFriend(friend) };
        invite.Click += async (_, _) => await InviteOneFriendAsync(friend);
        menu.Items.Add(invite); menu.ShowAt(anchor);
    }
    private async Task InviteOneFriendAsync(FriendInfo friend)
    {
        if (!CanInviteOneFriend(friend) || _partyViewModel.PartyId is not string confirmedParty) return;
        SingleFriendInviteSelection? selection = SingleFriendInviteSelection.Create(confirmedParty, friend, _friendsViewModel.Friends);
        if (selection is null) return;
        _singleInviteDialogOpen = true;
        bool confirmed = false;
        try
        {
            var dialog = new ContentDialog { XamlRoot = Nav.XamlRoot, Title = "Invite friend?",
                Content = new TextBlock { Text = $"Send one invitation to {friend.OnlineId} for your current party?", TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Send invitation", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close };
            confirmed = await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception) { }
        finally { _singleInviteDialogOpen = false; }
        if (!confirmed) return;
        FriendInfo? current = selection.ResolveConfirmed(confirmed, _partyViewModel.PartyId, _friendsViewModel.Friends);
        if (current is null || !CanInviteOneFriend(current))
        { InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = "Party or friend list changed; choose again."; return; }
        await RunOperation(async () =>
        {
            InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = "Sending selected invitation…";
            bool ok = await _friendsViewModel.InviteFriendsAsync(new[] { current }, _accountViewModel, _partyViewModel);
            Log(HistoryAction.InviteFriends, ok ? HistoryResult.Succeeded : HistoryResult.Failed, 1);
            InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = _friendsViewModel.StatusMessage;
        });
    }
    private async void RefreshFriendsButton_Click(object sender, RoutedEventArgs e) => await RunOperation(_friendsViewModel.RefreshFriendsAsync);

    private async void RefreshInvitationsButton_Click(object sender, RoutedEventArgs e) => await RunOperation(_friendsViewModel.RefreshInvitationsAsync);

    private async void InviteFriendsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_accountViewModel.IsSignedIn || !_partyViewModel.CanInvite || _partyViewModel.PartyId is not string confirmedParty || _operation) return;
        FriendInfo[] available = _friendsViewModel.Friends.ToArray();
        if (available.Length == 0) { InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = "Refresh friends before inviting."; return; }
        var list = new ListView { ItemsSource = available, SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 330, ItemTemplate = (DataTemplate)MainRoot.Resources["FriendRowTemplate"] };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(list, "Invite friend choices");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(list, "InviteFriendsChoices");
        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock { Text = "Select only the friends you want to invite to the current party.", TextWrapping = TextWrapping.Wrap });
        content.Children.Add(list);
        var dialog = new ContentDialog { XamlRoot = Nav.XamlRoot, Title = "Invite friends", Content = content, PrimaryButtonText = "Send invitations", CloseButtonText = "Cancel", IsPrimaryButtonEnabled = false };
        list.SelectionChanged += (_, _) => { int count = list.SelectedItems.Count; dialog.IsPrimaryButtonEnabled = count > 0; dialog.PrimaryButtonText = count > 0 ? $"Send {count} invitation(s)" : "Send invitations"; };
        if (await ShowUpdateTrackedDialogAsync(dialog) != ContentDialogResult.Primary) return;
        FriendInfo[] selected = list.SelectedItems.OfType<FriendInfo>().ToArray();
        if (_partyViewModel.PartyId != confirmedParty) { InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = "Party changed; select friends again."; return; }
        await RunOperation(async () =>
        {
            InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = "Sending selected invitations…";
            bool ok = await _friendsViewModel.InviteFriendsAsync(selected, _accountViewModel, _partyViewModel);
            Log(HistoryAction.InviteFriends, ok ? HistoryResult.Succeeded : HistoryResult.Failed, selected.Length);
            InviteResultText.Visibility = Visibility.Visible; InviteResultText.Text = _friendsViewModel.StatusMessage;
        });
    }

    private async void AcceptSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (InvitationsList.SelectedItem is InvitationInfo invitation)
        {
            if (invitation.Joining != "joinable") return;
            if (invitation.Kind == "game")
            {
                var dialog = new ContentDialog { XamlRoot = Nav.XamlRoot, Title = "Join game?", Content = "This sends the selected invitation to your linked console.", PrimaryButtonText = "Join game", CloseButtonText = "Cancel" };
                if (await ShowUpdateTrackedDialogAsync(dialog) != ContentDialogResult.Primary) return;
            }
            if (invitation.Kind == "party")
                await EnterPartyAsync(HistoryAction.AcceptPartyInvite, () => _friendsViewModel.AcceptInvitationAsync(invitation));
            else if (invitation.Kind == "game")
                await RunOperation(async () => Log(HistoryAction.AcceptGameInvite, await _friendsViewModel.AcceptInvitationAsync(invitation) ? HistoryResult.Succeeded : HistoryResult.Failed));
        }
    }

    private void ClearStoredTokensButton_Click(object sender, RoutedEventArgs e) { CancelInteractiveUpdate();ClearConversation(); _accountViewModel.ClearStoredTokens(); Log(HistoryAction.ClearSession, HistoryResult.Requested); }
    private void Log(HistoryAction action, HistoryResult result, int? count = null)
    {
        _history.Add(action, result, count); RefreshHistoryUi();
        _diagnostics.WriteAction(action, result);
        if (_diagnostics.Enabled) RefreshDebugStatus();
    }
    private void RefreshHistoryUi()
    {
        HistoryList.ItemsSource = _history.Entries.Select(e => e.Summary).ToArray();
        HistoryStatusText.Text = !_history.StorageAvailable ? "Local history storage unavailable. Recent entries may only be in memory." :
            _history.Entries.Count == 0 ? "No local activity recorded." : $"{_history.Entries.Count} recent local actions (max {LocalActionHistory.Limit}).";
    }
    private void ClearHistory_Click(object sender, RoutedEventArgs e) { _history.Clear(); RefreshHistoryUi(); }

    private void DebugDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        _diagnostics.SetEnabled(DebugDiagnosticsCheck.IsChecked == true);
        _lastBridgeState = _lastAccountState = _lastPartyState = null;
        CaptureDebugState();
        RefreshDebugStatus();
    }

    private void ClearDebug_Click(object sender, RoutedEventArgs e)
    {
        bool ok = _diagnostics.Clear();
        RefreshDebugStatus();
        if (ok) DebugStatusText.Text = _diagnostics.Enabled ? "Debug logs cleared. Logging remains on." : "Debug logs cleared. Logging is off.";
    }

    private void RefreshDebugStatus() => DebugStatusText.Text = !_diagnostics.StorageAvailable
        ? "Debug storage unavailable. Some entries may not have been recorded."
        : _diagnostics.Enabled ? "Debug logging is on for this session." : "Debug logging is off.";

    private void DebugWrite(DiagnosticOperation operation, DiagnosticOutcome outcome, DiagnosticError error = DiagnosticError.None)
    {
        if (!_diagnostics.Enabled) return;
        _diagnostics.Write(operation, outcome, error);
        if (!_windowClosed) RefreshDebugStatus();
    }

    private void CaptureDebugState()
    {
        if (!_diagnostics.Enabled) return;
        void Record(ref DiagnosticOutcome? previous, DiagnosticOperation operation, DiagnosticOutcome next)
        {
            if (previous == next) return;
            previous = next;
            DebugWrite(operation, next);
        }
        Record(ref _lastBridgeState, DiagnosticOperation.Bridge, _accountViewModel.IsBridgeAvailable ? DiagnosticOutcome.Available : DiagnosticOutcome.Unavailable);
        Record(ref _lastAccountState, DiagnosticOperation.AccountState, _accountViewModel.IsSignedIn ? DiagnosticOutcome.SignedIn : DiagnosticOutcome.SignedOut);
        var stage = !_partyViewModel.StatusKnown ? DiagnosticOutcome.StatusUnknown : _partyViewModel.Stage switch
        {
            "joining" => DiagnosticOutcome.Joining, "connecting" => DiagnosticOutcome.Connecting,
            "live" => DiagnosticOutcome.Live, "leaving" => DiagnosticOutcome.Leaving, "left" => DiagnosticOutcome.Left,
            "failed" => DiagnosticOutcome.Failed, "idle" => DiagnosticOutcome.Idle, _ => DiagnosticOutcome.Unknown
        };
        Record(ref _lastPartyState, DiagnosticOperation.PartyState, stage);
    }

    private bool CanUseConversation => !_windowClosed && !_portableApplyFinalizing && AppWindow.IsVisible &&
        (AppWindow.Presenter is not OverlappedPresenter p || p.State != OverlappedPresenterState.Minimized) &&
        _conversationForeground && _accountViewModel.IsSignedIn && !_accountViewModel.IsQrSignInActive && _conversationViewModel.IsAvailable;
    private void ClearConversation()
    {
        _conversationViewModel.Clear();
        AvatarView.ResetCache();
        _chatScrollOffset = 0;
        _conversationDue = _conversationListDue = DateTimeOffset.MinValue;
        ConversationInput.Text = string.Empty;
        UpdateConversationUi();
    }
    private static string ChatInitials(string name) => string.IsNullOrWhiteSpace(name) ? "?" : name[..Math.Min(2, name.Length)].ToUpperInvariant();
    private Uri? FriendAvatar(string accountId) => string.IsNullOrWhiteSpace(accountId) ? null :
        _friendsViewModel.Friends.FirstOrDefault(x => x.AccountId == accountId)?.AvatarUrl;
    private ChatRow MakeChatRow(PsnConversation chat)
    {
        var name = chat.DisplayName;
        // Match exact provider account IDs only; group avatars are not supplied.
        var avatar = !chat.IsGroup ? chat.Members.Select(m => FriendAvatar(m.AccountId)).FirstOrDefault(uri => uri is not null) : null;
        var preview = chat.Latest?.DisplayText ?? "";
        if (preview.Length > 90) preview = preview[..90] + "…";
        var time = chat.Latest?.SentAtUtc ?? chat.UpdatedAtUtc;
        if (time is not null) preview = time.Value.ToLocalTime().ToString("g") + (preview.Length > 0 ? " · " + preview : "");
        return new ChatRow(chat, ChatInitials(name), avatar, preview);
    }
    private ChatMessageRow MakeMessageRow(PsnTextMessage message)
    {
        string name = string.IsNullOrWhiteSpace(message.SenderOnlineId) ? "Unknown sender" : message.SenderOnlineId;
        var avatar = message.IsOwnMessage ? _accountViewModel.Identity?.AvatarUrl : FriendAvatar(message.SenderAccountId);
        return new ChatMessageRow(message.IsOwnMessage ? name + " (you)" : name, ChatInitials(name), avatar,
            message.SentAtUtc?.ToLocalTime().ToString("g") ?? "", message.DisplayText, message.IsOwnMessage ? HorizontalAlignment.Right : HorizontalAlignment.Left);
    }
    private void UpdateConversationUi()
    {
        if (_conversationViewModel is null || _accountViewModel is null || _updatingConversationUi || _windowClosed) return;
        _updatingConversationUi = true;
        try
        {
            var vm = _conversationViewModel;
            var friendsChanged = _shownChatFriends is null || !_shownChatFriends.SequenceEqual(_friendsViewModel.Friends);
            if (!ReferenceEquals(_shownConversationList, vm.Conversations) || friendsChanged)
            {
                _shownConversationList = vm.Conversations;
                GroupConversationList.ItemsSource = vm.Conversations.Where(x => x.IsGroup).Select(MakeChatRow).ToArray();
                DirectConversationList.ItemsSource = vm.Conversations.Where(x => !x.IsGroup).Select(MakeChatRow).ToArray();
            }
            var groups = (ChatRow[]?)GroupConversationList.ItemsSource ?? [];
            var direct = (ChatRow[]?)DirectConversationList.ItemsSource ?? [];
            var groupSelection = groups.FirstOrDefault(x => x.Conversation.Key == vm.Selected?.Key);
            var directSelection = direct.FirstOrDefault(x => x.Conversation.Key == vm.Selected?.Key);
            if (!Equals(GroupConversationList.SelectedItem, groupSelection)) GroupConversationList.SelectedItem = groupSelection;
            if (!Equals(DirectConversationList.SelectedItem, directSelection)) DirectConversationList.SelectedItem = directSelection;
            EmptyGroupChats.Visibility = groups.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyDirectChats.Visibility = direct.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_shownConversationMessages is null || !_shownConversationMessages.SequenceEqual(vm.Messages) || _shownThread != vm.Selected?.Key || friendsChanged)
            {
                // Scroll to newest only on thread selection or newly appended data, never on every UI tick.
                bool appended = _shownThread != vm.Selected?.Key || (_shownConversationMessages?.LastOrDefault()?.Id != vm.Messages.LastOrDefault()?.Id);
                _shownConversationMessages = vm.Messages;
                _shownThread = vm.Selected?.Key;
                var rows = vm.Messages.Select(MakeMessageRow).ToArray();
                ConversationMessagesList.ItemsSource = rows;
                if (appended && rows.Length > 0) ConversationMessagesList.ScrollIntoView(rows[^1]);
            }
            _shownChatFriends = _friendsViewModel.Friends;
            ConversationStatusText.Text = !_accountViewModel.IsSignedIn ? "Sign in to load existing conversations." : vm.StatusMessage;
            SelectedConversationText.Text = vm.Selected is { } selected ? $"{(selected.IsGroup ? "Group" : "Direct")} · {selected.DisplayName}" : "Choose a conversation";
            bool ready = CanUseConversation && !vm.IsBusy;
            GroupConversationList.IsEnabled = DirectConversationList.IsEnabled = CanUseConversation && !vm.IsSending;
            RefreshConversationsButton.IsEnabled = ready;
            RefreshThreadButton.IsEnabled = ready && vm.CanSend;
            OlderMessagesButton.IsEnabled = ready && vm.CanLoadOlder;
            ConversationInput.IsEnabled = CanUseConversation && vm.Selected is not null && !vm.IsSending;
            SendMessageButton.IsEnabled = ready && vm.CanSend && !string.IsNullOrWhiteSpace(ConversationInput.Text);
            CancelMessageRequestButton.IsEnabled = CanUseConversation && vm.IsBusy;
            EmptyConversationText.Text = vm.Selected is null ? "Select a chat to see its messages." : vm.IsBusy ? "Loading messages…" : "No messages loaded.";
            EmptyConversationText.Visibility = vm.Messages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ConversationMessagesList.Visibility = vm.Messages.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        finally { _updatingConversationUi = false; }
    }
    private async Task ConversationTickAsync()
    {
        if(_portableApplyFinalizing)return;
        if (!CanUseConversation)
        {
            if (_conversationPolling && !_conversationViewModel.IsSending) _conversationViewModel.Cancel();
            return;
        }
        if (_conversationPolling || _conversationViewModel.IsBusy || DateTimeOffset.UtcNow < _conversationDue) return;
        _conversationPolling = true;
        try
        {
            bool okay;
            if (DateTimeOffset.UtcNow >= _conversationListDue)
            {
                await _conversationViewModel.RefreshConversationsAsync();
                okay = _conversationViewModel.Conversations.Count > 0;
                _conversationListDue = DateTimeOffset.UtcNow.AddSeconds(okay ? 60 : 90);
            }
            else if (_conversationViewModel.Selected is not null) okay = await _conversationViewModel.RefreshSelectedAsync();
            else okay = true;
            _conversationDue = DateTimeOffset.UtcNow.AddSeconds(okay ? 20 : 60);
        }
        finally { _conversationPolling = false;PublishInteractiveUpdateState(); }
    }
    private async void RefreshConversations_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseConversation || _conversationViewModel.IsBusy) return;
        _conversationDue = DateTimeOffset.UtcNow.AddSeconds(20);
        await _conversationViewModel.RefreshConversationsAsync();
        _conversationListDue = DateTimeOffset.UtcNow.AddSeconds(60);
    }
    private async void Conversation_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingConversationUi || !CanUseConversation || _conversationViewModel.IsSending || sender is not ListView list || list.SelectedItem is not ChatRow chosen) return;
        ConversationInput.Text = string.Empty;
        _conversationDue = DateTimeOffset.UtcNow.AddSeconds(20);
        await _conversationViewModel.SelectAsync(chosen.Conversation.Key);
    }
    private async void RefreshThread_Click(object sender, RoutedEventArgs e) { if (CanUseConversation) { _conversationDue = DateTimeOffset.UtcNow.AddSeconds(20); await _conversationViewModel.RefreshSelectedAsync(); } }
    private async void LoadOlder_Click(object sender, RoutedEventArgs e) { if (CanUseConversation) { _conversationDue = DateTimeOffset.UtcNow.AddSeconds(20); await _conversationViewModel.LoadOlderAsync(); } }
    private void ConversationInput_Changed(object sender, TextChangedEventArgs e) {UpdateConversationUi();PublishInteractiveUpdateState();}
    private void ConversationInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != global::Windows.System.VirtualKey.Enter) return;
        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Shift);
        if ((shift & global::Windows.UI.Core.CoreVirtualKeyStates.Down) != 0) return;
        e.Handled = true;
        if (SendMessageButton.IsEnabled) SendMessage_Click(sender, e);
    }
    private async void SendMessage_Click(object sender, RoutedEventArgs e)
    {
        if (!CanUseConversation || !_conversationViewModel.CanSend || string.IsNullOrWhiteSpace(ConversationInput.Text)) return;
        string text = ConversationInput.Text;
        _conversationDue = DateTimeOffset.UtcNow.AddSeconds(20);
        if (await _conversationViewModel.SendAsync(text) && ConversationInput.Text == text) ConversationInput.Text = string.Empty;
    }
    private void CancelMessageRequest_Click(object sender, RoutedEventArgs e) => _conversationViewModel.Cancel();
    private void ConversationMic_Click(object sender, RoutedEventArgs e)
    {
        if (MuteButton.IsEnabled) MuteButton_Click(sender, e);
        else if (EnableMicButton.IsEnabled) EnableMicButton_Click(sender, e);
    }
    private void ConversationVoice_Click(object sender, RoutedEventArgs e) => Nav.SelectedItem = PartyFriendsNavItem;

    private void UpdateAccountUi()
    {
        CaptureDebugState();
        if (_loginTracked && _accountViewModel.IsSignedIn)
        { _loginTracked = false; Log(HistoryAction.Login, HistoryResult.Succeeded); }
        else if (_loginTracked && _accountViewModel.QrStep.ToString() == "Failed")
        { _loginTracked = false; Log(HistoryAction.Login, HistoryResult.Failed); }
        bool signedIn = _accountViewModel.IsSignedIn;
        long? session = signedIn && _conversationBridge?.IsMessagingAvailable == true ? _conversationBridge.ConversationSession : null;
        if (session != _visibleConversationSession) { _visibleConversationSession = session; ClearConversation(); }
        ConversationNavItem.Visibility = _conversationViewModel.IsAvailable ? Visibility.Visible : Visibility.Collapsed;
        UpdateConversationUi();
        AccountIdentity? identity = signedIn ? _accountViewModel.Identity : null;
        string identityLabel = identity?.Title ?? (signedIn ? "Signed in · profile unavailable" : "Not signed in");
        SignedInIdentityText.Text = identityLabel;
        Title = $"Squadock {_runningVersion}" + (signedIn ? $" | {identityLabel}" : string.Empty);
#if SQUADDOCK_QA_FIXTURE
        Title += " — synthetic QA fixture";
#endif
        AccountHeroTitle.Text = identity?.Title ?? (signedIn ? "Signed in" : "Connect your PlayStation account");
        AccountHeroDetail.Text = signedIn
            ? identity is null ? "Connected. Profile details are unavailable from this bridge snapshot." : "Connected to PlayStation Network."
            : "Use the approval page to sign in securely.";
        AccountHeroAvatar.Visibility = identity is null ? Visibility.Collapsed : Visibility.Visible;
        AccountHeroAvatar.Initials = identity?.Initials ?? "?";
        AccountHeroAvatar.AvatarUrl = identity?.AvatarUrl;
        if (_approvalNavigation.Observe(signedIn, _accountViewModel.QrStep))
            Nav.SelectedItem = PartyFriendsNavItem;
        AccountStatusText.Text = _accountViewModel.StatusMessage;
        ApprovalStatusText.Text = _accountViewModel.QrStatusMessage;
        ApprovalStatusText.Visibility = string.IsNullOrWhiteSpace(ApprovalStatusText.Text) ? Visibility.Collapsed : Visibility.Visible;
        StartApprovalButton.IsEnabled = _accountViewModel.CanStartQrSignIn;
        OpenApprovalButton.IsEnabled = _accountViewModel.CanOpenQrApprovalUrl;
        CancelApprovalButton.IsEnabled = _accountViewModel.CanCancelQrSignIn;
        CopyApprovalCodeButton.IsEnabled = _accountViewModel.CanOpenQrApprovalUrl && _accountViewModel.QrUserCode is not null;
        ApprovalPanel.Visibility = _accountViewModel.IsQrSignInActive ? Visibility.Visible : Visibility.Collapsed;
        ApprovalCodeText.Text = _accountViewModel.QrUserCode ?? string.Empty;
        if (_accountViewModel.IsQrSignInActive) _approvalTimer.Start(); else _approvalTimer.Stop();
        SignOutButton.IsEnabled = _accountViewModel.CanSignOut;
        UpdateControls();
    }

    private void UpdatePartyUi()
    {
        CaptureDebugState();
        PartyStatusText.Text = _partyViewModel.StatusMessage;
        PartyStatusText.Visibility = string.IsNullOrEmpty(PartyStatusText.Text) ? Visibility.Collapsed : Visibility.Visible;
        PartyStateText.Text = _partyViewModel.StateSummary;
        PartyHeaderText.Text = _partyViewModel.StateSummary;
        PartyIdDisplay.Text = _partyViewModel.PartyId is string id ? $"Party ID: {id}" : "Party ID: not assigned";
        RosterTitleText.Text = $"Party members ({_partyViewModel.Members.Count})";
        RosterEmptyText.Text = _partyViewModel.InParty ? "Waiting for participant details." : "Join a party to see its participants.";
        RosterEmptyText.Visibility = _partyViewModel.Members.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PartyMembersList.Visibility = _partyViewModel.Members.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(PartyMembersList.ItemsSource, _partyViewModel.Members))
            PartyMembersList.ItemsSource = _partyViewModel.Members;
        UpdateControls();
    }

    private void UpdateFriendsUi()
    {
        FriendsStatusText.Text = _friendsViewModel.FriendsLoadStatus;
        InvitationsStatusText.Text = _friendsViewModel.InvitationLoadStatus;
        FriendsTitleText.Text = $"Friends ({_friendsViewModel.Friends.Count})";
        InvitationsTitleText.Text = $"Incoming invitations ({_friendsViewModel.Invitations.Count})";
        _partyViewModel.MergeFriendAvatars(_friendsViewModel.Friends);
        FriendsList.Visibility = _friendsViewModel.Friends.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InvitationsList.Visibility = _friendsViewModel.Invitations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!ReferenceEquals(FriendsList.ItemsSource, _friendsViewModel.Friends))
            FriendsList.ItemsSource = _friendsViewModel.Friends;
        if (!ReferenceEquals(InvitationsList.ItemsSource, _friendsViewModel.Invitations))
            InvitationsList.ItemsSource = _friendsViewModel.Invitations;
        UpdateControls();
        UpdateConversationUi();
    }
    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void UpdateControls()
    {
        if (_accountViewModel is null || _partyViewModel is null) return;
        bool signedIn = _accountViewModel.IsBridgeAvailable && _accountViewModel.IsSignedIn;
        bool available = signedIn && _partyViewModel.PartyAvailable && _partyViewModel.StatusKnown;
        StatusHeaderMessage.Text = signedIn ? (_partyViewModel.CanInvite ? "Party ready for invitations." : _partyViewModel.StateSummary) :
            _accountViewModel.StatusMessage.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ? "Account status unavailable — checking bridge." : "Connect your account to manage parties and friends.";
        bool party = available && !_operation && !_accountViewModel.IsQrSignInActive;
        bool live = signedIn && _partyViewModel.IsLive;
        _audio?.SetLive(live);
        if (_audio?.RecordingActive == true && (!live || !_partyViewModel.StatusKnown ||
            _recordingScope?.Matches(_partyViewModel.PartyId, _partyViewModel.Members) != true))
        { _audio.StopRecording(); _recordingScope = null; }
        if (_audio?.RecordingActive != true) _recordingScope = null;
        // Only an explicit successful entry request arms playback. Never open capture here.
        if (_wasLive && !live) { _playbackPolicy.Cancel(); _speakerStartFailed = false; }
        _wasLive = live;
        if (!_operation && !_localAudioTest && _audio is not null &&
            _playbackPolicy.TryConsume(DateTimeOffset.UtcNow, signedIn, live && _partyViewModel.StatusKnown, _partyViewModel.Stage is "leaving" or "left" or "failed"))
        {
            bool ok = _audio.StartUnmutedSpeaker((SpeakerDeviceBox.SelectedItem as AudioDeviceInfo)?.Id ?? -1);
            _speakerStartFailed = !ok;
            Log(HistoryAction.Speaker, ok ? HistoryResult.On : HistoryResult.Failed);
        }
        if (_partyViewModel.IsMicrophoneMuted && _audio?.Capturing == true) _audio.StopMic();
        SignOutButton.IsEnabled = signedIn && !_operation;
        StartApprovalButton.IsEnabled = _accountViewModel.CanStartQrSignIn && !_operation;
        PartyIdBox.IsEnabled = JoinButton.IsEnabled = party && !_partyViewModel.InParty && !_partyViewModel.AwaitingParty;
        CreatePartyButton.IsEnabled = party && !_partyViewModel.InParty && !_partyViewModel.AwaitingParty;
        LeaveButton.IsEnabled = party && _partyViewModel.InParty;
        bool capture = _audio?.Capturing == true;
        bool speaker = _audio?.SpeakerOn == true;
        MuteButton.IsEnabled = party && live && (capture || !_partyViewModel.IsMicrophoneMuted);
        SilenceButton.IsEnabled = party && live && capture;
        EnableMicButton.IsEnabled = party && live && !capture && !_localAudioTest && _audio is not null;
        SpeakerButton.IsEnabled = party && live && !_localAudioTest && _audio is not null;
        SpeakerButton.Content = speaker ? "Party speaker: on" : "Party speaker: off";
        SpeakerMuteButton.IsEnabled = party && live && _audio is not null;
        SpeakerMuteButton.Content = _audio?.SpeakerMuted == true ? "Speaker mute: on" : "Speaker mute: off";
        var voiceCardVisibility = signedIn && _partyViewModel.InParty ? Visibility.Visible : Visibility.Collapsed;
        if (ConversationVoiceCard.Visibility != voiceCardVisibility)
        {
            ConversationVoiceCard.Visibility = voiceCardVisibility;
            UpdateChatTimelineHeight();
        }
        ConversationVoiceState.Text = "Current voice party · " + _partyViewModel.StateSummary;
        ConversationVoiceRoster.Text = _partyViewModel.Members.Count == 0 ? "Waiting for participants." :
            string.Join(" · ", _partyViewModel.Members.Select(m => m.OnlineId + (m.IsTalking && !m.IsMuted ? " (speaking)" : "")));
        ConversationMicButton.Content = capture ? "Mute mic" : "Enable mic";
        ConversationMicButton.IsEnabled = MuteButton.IsEnabled || EnableMicButton.IsEnabled;
        ConversationSpeakerButton.Content = _audio?.SpeakerMuted == true ? "Unmute speaker" : "Mute speaker";
        ConversationSpeakerButton.IsEnabled = SpeakerMuteButton.IsEnabled;
        AudioStatusText.Text = $"Capture {(capture ? "on" : "off")} · Speaker {(speaker ? "on" : "off")}" +
            (_speakerStartFailed ? " · Could not open speaker. Select a device and retry." : "");
        bool recording = _audio?.RecordingActive == true;
        RecordingHeaderPanel.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        RecordingStatusText.Text = _audio?.RecordingStatus ?? "Recording unavailable: native bridge required.";
        StartRecordingButton.IsEnabled = CanStartVoiceRecording;
        StopRecordingButton.IsEnabled = recording;
        _tray?.SetMicState(capture, recording);
        _overlay?.Render(_partyViewModel.Members, capture, speaker);
        MicDeviceBox.IsEnabled = !capture && !_localAudioTest;
        SpeakerDeviceBox.IsEnabled = !speaker && !_localAudioTest;
        MicTestButton.IsEnabled = !capture && !_localAudioTest;
        TestToneButton.IsEnabled = !speaker && !_localAudioTest;
        RefreshFriendsButton.IsEnabled = signedIn && !_operation && !_friendsViewModel.IsRefreshingFriends;
        RefreshInvitationsButton.IsEnabled = signedIn && !_operation && !_friendsViewModel.IsRefreshingInvitations;
        InviteFriendsButton.IsEnabled = party && _partyViewModel.CanInvite && _friendsViewModel.Friends.Count > 0;
        InviteHintText.Text = !_partyViewModel.StatusKnown ? "Waiting for confirmed party status." : !_partyViewModel.CanInvite ? "Create or join a party and wait for its ID." : _friendsViewModel.Friends.Count == 0 ? "Refresh friends to invite someone." : "Choose one or more friends, then send the invitations.";
        AcceptSelectedButton.IsEnabled = signedIn && !_operation && InvitationsList.SelectedItem is InvitationInfo { Joining: "joinable" } invitation && (invitation.Kind == "game" || (party && !_partyViewModel.InParty && invitation.Kind == "party"));
        PublishInteractiveUpdateState();
    }
}
