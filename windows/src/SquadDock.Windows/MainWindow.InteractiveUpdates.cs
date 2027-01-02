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
    private bool IsInteractiveUpdateIdle()
    {
        if(!_interactiveUpdateInitialized||_windowClosed)return false;
        bool visible;
        try{visible=AppWindow.IsVisible&&(AppWindow.Presenter is not OverlappedPresenter p||p.State!=OverlappedPresenterState.Minimized);}
        catch(Exception){return false;}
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
        return InteractiveUpdateIdlePolicy.IsIdle(evidence);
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
        bool idle=IsInteractiveUpdateIdle();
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
        VerifiedUpdateNotes.Text=string.Empty;VerifiedUpdateNotes.Visibility=Visibility.Collapsed;
    }

    private void CancelInteractiveUpdate()
    {
        if(!_interactiveUpdateBusy)return;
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
            // Keep a verified user-approved ZIP accessible, but do not claim
            // any application changes. Apply capability is not qualified yet.
            RevealVerifiedUpdateButton.Visibility=Visibility.Visible;
            UpdateStatusText.Text=lifetime.IsCancellationRequested
                ?"Verified ZIP was saved, but update preparation was cancelled. No app changes."
                :$"Complete application ZIP and payload inventory verified ({staged.Inspection.Files.Count()} files). App unchanged. Automatic app-only apply is unavailable until a qualified portable maintenance component is present; Program Files will not be modified.";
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
