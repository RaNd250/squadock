// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.UI.Xaml;
using SquadDock.Core.SquadBridge;
using SquadDock.Core.Storage;
using SquadDock.Core.ViewModels;
using SquadDock.Windows.Audio;

namespace SquadDock.Windows;

/// <summary>
/// Composition root: opens the native squadbridge (never throwing on a
/// missing/incompatible DLL, see <see cref="SquadBridgeClient.TryOpen"/>),
/// builds the 3 Milestone 2 view models over it and the in-memory token
/// store (DPAPI is staged but not activated), and routes every status_json
/// push from the bridge's worker thread to the view models that care about
/// it. No PSN call is ever made from here: opening the bridge only
/// establishes the native handle, it does not sign in.
/// </summary>
public partial class App : Application
{
    private MainWindow? _window;
    private ISquadBridge? _bridge;
    private WindowsPartyAudio? _audio;
    private AccountViewModel? _accountViewModel;
    private PartyViewModel? _partyViewModel;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
#if SQUADDOCK_QA_FIXTURE
        ISquadBridge? bridge = new QaFixtureBridge();
        string? error = null;
#else
        (ISquadBridge? bridge, string? error) = SquadBridgeClient.TryOpen(onStatus: OnBridgeStatus, onPlayback: samples => _audio?.FeedPlayback(samples));
#endif
        _bridge = bridge;
        _audio = bridge is null ? null : new WindowsPartyAudio(bridge);

        ITokenStore tokenStore = new InMemoryTokenStore();
        _accountViewModel = new AccountViewModel(bridge, tokenStore);
        _partyViewModel = new PartyViewModel(bridge);
        var friendsViewModel = new FriendsViewModel(bridge);
        var conversationViewModel = new ConversationViewModel(bridge);

        _window = new MainWindow(_accountViewModel, _partyViewModel, friendsViewModel, conversationViewModel, bridge as SquadDock.Core.SquadBridge.IConversationBridge, error, _audio);
        _window.Closed += (_, _) =>
        {
            _audio?.Dispose();
            _audio = null;
            _bridge?.Dispose();
            _bridge = null;
        };
        _window.Activate();
        _window.InitializeTray();

        _ = _window.TrackInitialUpdateReadsAsync();
        // Friends/invitations refresh only on explicit user action.
    }

    /// <summary>
    /// Invoked on a bridge-owned native thread (see ISquadBridge's remarks):
    /// must not block and must not call back into the bridge. Both view
    /// models marshal their own property-change notifications back to the
    /// UI thread, so this just fans the snapshot out to them.
    /// </summary>
    private void OnBridgeStatus(string statusJson)
    {
        _window?.DispatcherQueue.TryEnqueue(() =>
        {
            _accountViewModel?.ApplyStatusJson(statusJson);
            _partyViewModel?.ApplyStatusJson(statusJson);
        });
    }
}
