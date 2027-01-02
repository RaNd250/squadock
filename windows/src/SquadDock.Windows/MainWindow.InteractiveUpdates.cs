// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SquadDock.Core.Updates;
using SquadDock.Windows.Desktop;

namespace SquadDock.Windows;

public sealed partial class MainWindow
{
    private sealed record UpdateSession(bool SignedIn,string? Identity,long? MessagingSession);
    private sealed record ApplyIdleSnapshot(InteractiveUpdateIdleObservation Evidence,long PollTimestamp);
    private ApplyIdleSnapshot? _portableApplySnapshot;
    private bool _portableApplyEligible,_portableApplyHandoffStarted,_portableApplyFinalizing,_portableApplyExitAuthorized,_portableApplyPendingInspection;
    private long _portableApplyAmbiguousSince;
    private InteractiveReleaseNotice? _interactiveRelease;
    private PortableStagedDownload? _verifiedArchive;
    private readonly DispatcherTimer _interactiveUpdateTimer=new(){Interval=TimeSpan.FromSeconds(1)};
    private UpdateSession? _interactiveUpdateSession;
    private CancellationTokenSource? _interactiveUpdateCancellation;
    private bool _interactiveUpdateInitialized,_interactiveUpdateBusy,_initialUpdateReadsPending;
    private int _otherUpdateDialogs;
    private long _lastInteractiveUpdatePoll;

    private void InitializeInteractiveUpdateUi()
    {
        _interactiveUpdateInitialized=true;
        AppWindow.Changed+=(_,_)=>{if(DispatcherQueue.HasThreadAccess)PublishInteractiveUpdateState();else DispatcherQueue.TryEnqueue(PublishInteractiveUpdateState);};
        _interactiveUpdateTimer.Tick+=(_,_)=>PublishInteractiveUpdateState();
        _interactiveUpdateTimer.Start();
    }

    internal async Task TrackInitialUpdateReadsAsync()
    {
        _initialUpdateReadsPending=true;PublishInteractiveUpdateState();
        try{await Task.WhenAll(_accountViewModel.RefreshAsync(),_partyViewModel.RefreshAsync());}
        catch(Exception){}
        finally{_initialUpdateReadsPending=false;PublishInteractiveUpdateState();}
    }

    private void RecordInteractiveUpdatePoll()
    {
        _lastInteractiveUpdatePoll=_accountViewModel.StatusKnown&&_partyViewModel.StatusKnown&&
            _accountViewModel.IsSignedIn==_partyViewModel.StatusSignedIn?Stopwatch.GetTimestamp():0;
    }

    private UpdateSession CurrentUpdateSession()=>new(_accountViewModel.IsSignedIn,
        _accountViewModel.IsSignedIn?_accountViewModel.Identity?.OnlineId:null,
        _accountViewModel.IsSignedIn&&_conversationBridge?.IsMessagingAvailable==true?_conversationBridge.ConversationSession:null);

    // Every read here is on the UI dispatcher. Download worker never accesses
    // XAML/PSN; cancellation token is the cross-thread notification.
    private bool IsInteractiveUpdateIdle()=>CaptureInteractiveUpdateEvidence() is {} evidence&&InteractiveUpdateIdlePolicy.IsIdle(evidence);
    private InteractiveUpdateIdleObservation? CaptureInteractiveUpdateEvidence()
    {
        if(!_interactiveUpdateInitialized||_windowClosed)return null;
        bool visible;
        try{visible=AppWindow.IsVisible&&(AppWindow.Presenter is not OverlappedPresenter p||p.State!=OverlappedPresenterState.Minimized);}
        catch(Exception){return null;}
        var current=CurrentUpdateSession();
        bool accountKnown=_accountViewModel.IsBridgeAvailable&&_accountViewModel.StatusKnown&&
            (!current.SignedIn||(!string.IsNullOrWhiteSpace(current.Identity)&&
                (_conversationBridge?.IsMessagingAvailable!=true||current.MessagingSession is not null)));
        bool operationIdle=!_initialUpdateReadsPending&&!_operation&&!_localAudioTest&&!_partyViewModel.IsBusy&&
            !_accountViewModel.IsQrSignInActive&&!_loginTracked&&!_conversationViewModel.IsSending&&
            (!_conversationViewModel.IsBusy||_conversationPolling)&&!_checkingUpdate;
        var evidence=new InteractiveUpdateIdleObservation(visible,accountKnown,
            _partyViewModel.IsBridgeAvailable&&_partyViewModel.StatusKnown&&(!current.SignedIn||_partyViewModel.PartyAvailable),
            _accountViewModel.IsSignedIn==_partyViewModel.StatusSignedIn,
            _partyViewModel.UpdateIdleKnown&&!_partyViewModel.IsMicrophoneEnabled,
            _audio is not null,_audio?.UpdateAudioIdle==true,operationIdle,
            !_recordConsentOpen&&!_singleInviteDialogOpen&&_otherUpdateDialogs==0,
            string.IsNullOrWhiteSpace(ConversationInput.Text),
            _interactiveUpdateSession is null||_interactiveUpdateSession==current,
            _interactiveUpdateCancellation?.IsCancellationRequested==true,
            _lastInteractiveUpdatePoll==0?TimeSpan.MaxValue:Stopwatch.GetElapsedTime(_lastInteractiveUpdatePoll));
        return evidence;
    }
    // Worker uses only an immutable dispatcher snapshot and actual monotonic
    // age. No XAML/PSN calls across the native handoff thread.
    private bool ReadPortableApplyIdle(CancellationToken ct)
    {
        var snapshot=Volatile.Read(ref _portableApplySnapshot);
        if(snapshot is null||ct.IsCancellationRequested)return false;
        TimeSpan age=snapshot.PollTimestamp==0?TimeSpan.MaxValue:Stopwatch.GetElapsedTime(snapshot.PollTimestamp);
        return InteractiveUpdateIdlePolicy.IsIdle(snapshot.Evidence with{SinceConfirmedBridgePoll=age});
    }

    private static bool CanPrepareNotice(InteractiveReleaseNotice? notice)=>notice is {CanDownload:true,BetaNumber:not null};
    private static bool NormalUpdateContext()
    {
#if SQUADDOCK_QA_FIXTURE
        return true;
#else
        return Environment.UserInteractive&&Environment.Is64BitOperatingSystem&&Environment.Is64BitProcess&&Program.VerifiedUnelevatedToken();
#endif
    }

    private void PublishInteractiveUpdateState()
    {
        if(!_interactiveUpdateInitialized||_windowClosed)return;
        var evidence=CaptureInteractiveUpdateEvidence();
        Volatile.Write(ref _portableApplySnapshot,evidence is null?null:new ApplyIdleSnapshot(evidence,_lastInteractiveUpdatePoll));
        bool idle=evidence is not null&&InteractiveUpdateIdlePolicy.IsIdle(evidence);
        if(_portableApplyAmbiguousSince!=0&&!InteractiveUpdateIdlePolicy.HoldUnrelatedCloseAfterAmbiguousHandoff(Stopwatch.GetElapsedTime(_portableApplyAmbiguousSince)))
        {
            _portableApplyAmbiguousSince=0;
            if(_portableApplyPendingInspection)ApplyVerifiedUpdateStatus.Text="Preparation was not confirmed. You can close Squadock normally; inspect the pending portable state before attempting another update.";
        }
        ApplyVerifiedUpdateButton.IsEnabled=_portableApplyEligible&&!_portableApplyPendingInspection&&_verifiedArchive is not null&&!_interactiveUpdateBusy&&idle;
        PrepareVerifiedUpdateButton.IsEnabled=CanPrepareNotice(_interactiveRelease)&&_verifiedArchive is null&&!_interactiveUpdateBusy&&idle;
        if(_interactiveUpdateBusy&&!idle)CancelInteractiveUpdate();
    }

    private async Task<ContentDialogResult> ShowUpdateTrackedDialogAsync(ContentDialog dialog)
    {
        _otherUpdateDialogs++;PublishInteractiveUpdateState();
        try{return await dialog.ShowAsync();}
        finally{_otherUpdateDialogs--;PublishInteractiveUpdateState();}
    }

    private static string ReleaseLabel(InteractiveReleaseNotice notice)
        =>$"Version {notice.Version}{(notice.BetaNumber is int beta?$" Beta {beta}":"")}";
    private void SetVerifiedUpdateNotice(InteractiveReleaseNotice? notice,bool startup)
    {
        _interactiveRelease=notice;
        _updateReleasePage=notice?.ReleasePage;
        if(notice is null){UpdateStatusText.Text="No newer public Windows app release found.";return;}
        string message=ReleaseLabel(notice)+" is available on GitHub. "+
            (CanPrepareNotice(notice)?"An immutable full ZIP is eligible for explicit download and verification.":
                notice.CanDownload?"This stable release is view-only in the beta ZIP preparation path.":
                "This release is view-only: immutable ZIP identity and digest are not available.");
        UpdateStatusText.Text=message;
        UpdateReleasePageButton.Visibility=Visibility.Visible;
        UpdateNoticeBanner.Message=message;UpdateNoticeBanner.IsOpen=startup;
        VerifiedUpdateNotes.Text=notice.ReleaseNotes;
        VerifiedUpdateNotes.Visibility=string.IsNullOrWhiteSpace(notice.ReleaseNotes)?Visibility.Collapsed:Visibility.Visible;
        PrepareVerifiedUpdateButton.Visibility=CanPrepareNotice(notice)?Visibility.Visible:Visibility.Collapsed;
        PublishInteractiveUpdateState();
    }
    private void ResetVerifiedUpdateNotice()
    {
        _interactiveRelease=null;_verifiedArchive?.Dispose();_verifiedArchive=null;
        PrepareVerifiedUpdateButton.Visibility=Visibility.Collapsed;PrepareVerifiedUpdateButton.IsEnabled=false;
        RevealVerifiedUpdateButton.Visibility=Visibility.Collapsed;
        _portableApplyEligible=false;ApplyVerifiedUpdateButton.Visibility=Visibility.Collapsed;ApplyVerifiedUpdateButton.IsEnabled=false;
        if(!_portableApplyPendingInspection){ApplyVerifiedUpdateStatus.Text=string.Empty;ApplyVerifiedUpdateStatus.Visibility=Visibility.Collapsed;}
        VerifiedUpdateNotes.Text=string.Empty;VerifiedUpdateNotes.Visibility=Visibility.Collapsed;
    }

    private void CancelInteractiveUpdate()
    {
        if(!_interactiveUpdateBusy||_portableApplyExitAuthorized)return;
        var snapshot=Volatile.Read(ref _portableApplySnapshot);
        if(snapshot is not null)Volatile.Write(ref _portableApplySnapshot,snapshot with{Evidence=snapshot.Evidence with{CancellationRequested=true}});
        try{_interactiveUpdateCancellation?.Cancel();}catch(ObjectDisposedException){}
    }
    private void CancelVerifiedUpdate_Click(object sender,RoutedEventArgs e)=>CancelInteractiveUpdate();

    private async void PrepareVerifiedUpdate_Click(object sender,RoutedEventArgs e)
    {
        if(_interactiveRelease is not {CanDownload:true,BetaNumber:not null} notice||_interactiveUpdateBusy||!IsInteractiveUpdateIdle())return;
        if(!NormalUpdateContext()){UpdateStatusText.Text="ZIP preparation requires a normal interactive x64 Windows user. No app changes.";return;}
        _interactiveUpdateBusy=true;_interactiveUpdateSession=CurrentUpdateSession();
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(10));_interactiveUpdateCancellation=lifetime;
        PrepareVerifiedUpdateButton.IsEnabled=false;CheckUpdatesButton.IsEnabled=false;
        CancelVerifiedUpdateButton.Visibility=Visibility.Visible;
        try
        {
            // Fixed plain-text confirmation. No file/network action until the
            // actual user chooses the default-Cancel dialog's primary button.
            var dialog=new ContentDialog{XamlRoot=Nav.XamlRoot,Title="Download verified application ZIP?",
                Content=new TextBlock{TextWrapping=TextWrapping.Wrap,Text=
                    $"{ReleaseLabel(notice)}\n{notice.ZipName}\n{notice.Size:N0} bytes\nSHA-256: {notice.Sha256}\n\n"+
                    "The immutable GitHub release digest verifies these bytes, not a publisher signature. This app-only ZIP is not an installer. Download and inspect it? Your current app and account data will not be changed."},
                PrimaryButtonText="Download and verify ZIP",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
            if(await dialog.ShowAsync()!=ContentDialogResult.Primary||lifetime.IsCancellationRequested||!IsInteractiveUpdateIdle())
            {if(!_windowClosed)UpdateStatusText.Text="App update preparation cancelled. No app changes.";return;}
#if SQUADDOCK_QA_FIXTURE
            // Synthetic candidate never enters any real HTTP/filesystem stage.
            UpdateStatusText.Text="Fixture download selected; no network, ZIP or app change.";
#else
            _verifiedArchive?.Dispose();_verifiedArchive=null;RevealVerifiedUpdateButton.Visibility=Visibility.Collapsed;
            UpdateStatusText.Text="Downloading and verifying the complete application ZIP…";
            using var client=new InteractiveUpdateClient();
            var staged=await Task.Run(()=>PortableUpdateStaging.StageAsync(client,notice,_runningVersion,true,lifetime.Token),lifetime.Token);
            if(_windowClosed){staged.Dispose();return;}
            _verifiedArchive=staged;
            // Verified bytes do not grant install authority. The separately
            // reviewed fixed portable enrollment/maintenance probe is the only
            // possible apply eligibility, and is currently hard disabled.
            RevealVerifiedUpdateButton.Visibility=Visibility.Visible;
            UpdateStatusText.Text=lifetime.IsCancellationRequested
                ?"Verified ZIP was saved, but update preparation was cancelled. No app changes."
                :$"Complete application ZIP and payload inventory verified ({staged.Inspection.Files.Count()} files). App unchanged.";
            ApplyVerifiedUpdateButton.Visibility=Visibility.Visible;ApplyVerifiedUpdateStatus.Visibility=Visibility.Visible;
            _portableApplyEligible=!lifetime.IsCancellationRequested&&!_portableApplyPendingInspection&&
                await Task.Run(PortableInteractiveHandoff.MayOfferApply);
            if(!_windowClosed&&!_portableApplyPendingInspection)
                ApplyVerifiedUpdateStatus.Text=_portableApplyEligible?"Eligible fixed portable app. Apply requires a separate explicit approval and safe voluntary exit.":
                    "Application-only apply is unavailable for this build or installation. Program Files will not be modified; verified ZIP remains available.";
#endif
        }
        catch(OperationCanceledException){if(!_windowClosed)UpdateStatusText.Text="App update preparation cancelled. No app changes.";}
        catch(Exception){if(!_windowClosed)UpdateStatusText.Text="Could not verify or prepare this application ZIP. No app changes. Open the public release page to review it.";}
        finally
        {
            _interactiveUpdateCancellation=null;_interactiveUpdateSession=null;_interactiveUpdateBusy=false;
            if(!_windowClosed){CancelVerifiedUpdateButton.Visibility=Visibility.Collapsed;CheckUpdatesButton.IsEnabled=true;PublishInteractiveUpdateState();}
        }
    }

    private bool ApplyPendingReadsClear()=>!_initialUpdateReadsPending&&!_polling&&!_conversationPolling&&
        !_conversationViewModel.IsBusy&&!_friendsViewModel.IsRefreshingFriends&&!_friendsViewModel.IsRefreshingInvitations&&
        !_partyViewModel.IsBusy&&!_operation&&!_localAudioTest&&!_recordConsentOpen&&!_singleInviteDialogOpen&&_otherUpdateDialogs==0;

    private async void ApplyVerifiedUpdate_Click(object sender,RoutedEventArgs e)
    {
#if SQUADDOCK_QA_FIXTURE
        await Task.CompletedTask;return; // no real filesystem/maintenance handoff in synthetic UI
#else
        if(_verifiedArchive is not {} staged||!_portableApplyEligible||_portableApplyPendingInspection||
            _interactiveUpdateBusy||!NormalUpdateContext()||!IsInteractiveUpdateIdle())return;
        _interactiveUpdateBusy=true;_interactiveUpdateSession=CurrentUpdateSession();
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(10));_interactiveUpdateCancellation=lifetime;
        ApplyVerifiedUpdateButton.IsEnabled=false;CheckUpdatesButton.IsEnabled=false;CancelVerifiedUpdateButton.Visibility=Visibility.Visible;
        bool explicitApproval=false,acknowledged=false;
        try
        {
            // Distinct affirmative consent after the actual verified ZIP.
            // No installer/elevation; Pending may require owner inspection.
            var dialog=new ContentDialog{XamlRoot=Nav.XamlRoot,Title="Apply verified app update?",
                Content=new TextBlock{TextWrapping=TextWrapping.Wrap,Text=
                    $"{ReleaseLabel(staged.Notice)}\n{staged.Inspection.Files.Count()} verified application files.\n\n"+
                    "Replace only the fixed portable application payload after Squadock voluntarily exits. Account data is not part of the update. A signed publisher certificate is not established by the GitHub digest. If preparation is interrupted, the portable transaction may need inspection before another attempt. Continue only when finished with voice, chats and recording."},
                PrimaryButtonText="Apply and exit Squadock",CloseButtonText="Cancel",DefaultButton=ContentDialogButton.Close};
            explicitApproval=await dialog.ShowAsync()==ContentDialogResult.Primary;
            if(!explicitApproval||lifetime.IsCancellationRequested||!IsInteractiveUpdateIdle())
            {if(!_windowClosed)ApplyVerifiedUpdateStatus.Text="App-only apply cancelled before handoff. No application changes.";return;}
            PublishInteractiveUpdateState();
            _portableApplyHandoffStarted=true;
            ApplyVerifiedUpdateStatus.Text="Preparing the exact portable transaction. Squadock stays open until the verified handoff and safe idle exit.";
            using var client=new InteractiveUpdateClient();
            acknowledged=await Task.Run(()=>PortableInteractiveHandoff.PrepareAndLaunchAsync(client,staged,true,
                ()=>ReadPortableApplyIdle(lifetime.Token),lifetime.Token),lifetime.Token);
            if(!acknowledged||lifetime.IsCancellationRequested||!IsInteractiveUpdateIdle())return;
            // Do not start new ordinary reads. Wait briefly for all existing
            // reads to finish without cancelling a send, recording or voice.
            _portableApplyFinalizing=true;
            _partyTimer.Stop();_conversationTimer.Stop();_controllerTimer.Stop();_approvalTimer.Stop();_interactiveUpdateTimer.Stop();
            Nav.IsEnabled=false;MainRoot.IsHitTestVisible=false;
            var wait=Stopwatch.StartNew();
            while(!ApplyPendingReadsClear()&&wait.Elapsed<TimeSpan.FromSeconds(2)&&!lifetime.IsCancellationRequested)await Task.Delay(50);
            var final=CaptureInteractiveUpdateEvidence();
            if(final is null||!InteractiveUpdateIdlePolicy.MayVoluntarilyExit(final,explicitApproval,acknowledged,ApplyPendingReadsClear()))return;
            // Same dispatcher turn: normal app-owned close, no process stop
            // or forced bridge/party action. Helper independently checks
            // actual held normal exit and every other client before apply.
            _portableApplyExitAuthorized=true;_reallyClose=true;
            try{Close();}
            catch(Exception){_portableApplyExitAuthorized=false;_reallyClose=false;throw;}
        }
        catch(Exception){/* uncertain handoff stays pending, no forced exit */}
        finally
        {
            bool handoffWasStarted=_portableApplyHandoffStarted;
            if(!_portableApplyExitAuthorized&&handoffWasStarted)
            {
                _portableApplyPendingInspection=true;_portableApplyEligible=false;
                // False or exception can follow a persisted Pending record
                // or an ambiguous final receipt. Helper's exit window is 45s;
                // hold this client alive for 50s from after handoff returns.
                _portableApplyAmbiguousSince=Stopwatch.GetTimestamp();
                if(!_windowClosed)ApplyVerifiedUpdateStatus.Text="Portable apply was not confirmed. Squadock remains open while the helper exit window expires. A pending transaction may require explicit inspection; no automatic retry or reset.";
            }
            _portableApplyHandoffStarted=false;_interactiveUpdateCancellation=null;_interactiveUpdateSession=null;_interactiveUpdateBusy=false;
            if(!_windowClosed&&!_portableApplyExitAuthorized)
            {
                if(_portableApplyFinalizing)
                {
                    _portableApplyFinalizing=false;Nav.IsEnabled=true;MainRoot.IsHitTestVisible=true;
                    _partyTimer.Start();_conversationTimer.Start();_controllerTimer.Start();_interactiveUpdateTimer.Start();
                    if(_accountViewModel.IsQrSignInActive)_approvalTimer.Start();
                }
                CancelVerifiedUpdateButton.Visibility=Visibility.Collapsed;CheckUpdatesButton.IsEnabled=true;PublishInteractiveUpdateState();
            }
        }
#endif
    }

    private bool BlockPortableApplyClose()
    {
        if(_portableApplyExitAuthorized)return false;
        if(_portableApplyHandoffStarted||_portableApplyFinalizing||
            (_portableApplyAmbiguousSince!=0&&InteractiveUpdateIdlePolicy.HoldUnrelatedCloseAfterAmbiguousHandoff(Stopwatch.GetElapsedTime(_portableApplyAmbiguousSince))))
        {
            CancelInteractiveUpdate();
            if(!_windowClosed)ApplyVerifiedUpdateStatus.Text="Apply exit is uncertain. Squadock remains open until the bounded helper exit window has expired.";
            return true;
        }
        return false;
    }

    private void RevealVerifiedUpdate_Click(object sender,RoutedEventArgs e)
    {
        if(_windowClosed||_verifiedArchive is null)return;
#if !SQUADDOCK_QA_FIXTURE
        try{_verifiedArchive.RevealInExplorer();}
        catch(Exception){UpdateStatusText.Text="Could not reveal the verified ZIP. No app changes.";}
#endif
    }

    private void CloseInteractiveUpdateUi()
    {
        _interactiveUpdateTimer.Stop();CancelInteractiveUpdate();
        _verifiedArchive?.Dispose();_verifiedArchive=null;
    }
}
