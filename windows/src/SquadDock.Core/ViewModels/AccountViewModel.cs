// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using SquadDock.Core.SquadBridge;
using SquadDock.Core.Storage;
using static SquadDock.Core.ViewModels.BridgeJsonParsing;

namespace SquadDock.Core.ViewModels;

/// <summary>
/// QR/code-approval sign-in step, mirroring the stable "step" values of
/// sb_qr_state_json exactly (native/chiaki-party/squadbridge.h) plus
/// <see cref="Idle"/> for "never started or already reset by this view
/// model" — a state the native snapshot itself cannot express, since its own
/// idle default step is "preparing".
/// </summary>
public enum QrSignInStep
{
    Idle,
    Preparing,
    AwaitingApproval,
    SigningIn,
    SignedIn,
    Failed,
}

/// <summary>
/// Account &amp; Login page state. Depends only on <see cref="ISquadBridge"/>
/// (nullable: a null bridge means <see cref="SquadBridge.SquadBridgeClient.TryOpen"/>
/// failed, see its <c>Client</c>/<c>Error</c> result) and, for sign-out,
/// <see cref="ITokenStore"/>. Never throws out of a public member: every
/// bridge call is wrapped so a native/marshaling failure surfaces as
/// <see cref="StatusMessage"/>/<see cref="QrStatusMessage"/> text instead of
/// an unhandled exception reaching the UI thread.
///
/// QR/code-approval sign-in (<see cref="StartQrSignInAsync"/>,
/// <see cref="PollQrStateAsync"/>, <see cref="CancelQrSignInAsync"/>) wires
/// straight to <see cref="ISquadBridge.QrSignInStart"/>/<see cref="ISquadBridge.QrState"/>/
/// <see cref="ISquadBridge.QrSignInCancel"/> exactly as documented there and
/// in squadbridge.h: this view model adds no independent auth mechanism, and
/// the six-digit code and approval URL are exposed only via
/// <see cref="QrUserCode"/>/<see cref="QrApprovalUrl"/> for direct display to
/// the person signing in — never folded into <see cref="QrStatusMessage"/>,
/// logged or persisted. <see cref="QrApprovalUrl"/> is null unless the raw
/// approval_url is an absolute https URL on a known PSN sign-in host, so a
/// UI can safely offer to open it in the system browser without relaying an
/// untrusted string. Starting, cancelling and opening the approval URL only
/// ever happen when a UI calls these members in response to an explicit user
/// action; polling is expected to run from a UI timer only while
/// <see cref="IsQrSignInActive"/> is true.
/// </summary>
public sealed class AccountViewModel : ViewModelBase
{
    /// <summary>
    /// Hosts the native bridge's approval_url is allowed to point to. The
    /// native library talks to real PSN infrastructure (chiaki-ng-core's
    /// sign_in_with_qr); this is not a redirect allowlist we invented, it is
    /// strict validation of what that library is documented to return.
    /// </summary>
    private static readonly string[] AllowedQrApprovalHosts = { "sign-in.sony.com", "my.account.sony.com", "account.sony.com", "id.sonyentertainmentnetwork.com", "www.playstation.com" };

    /// <summary>Mirrors pcpsparty/squadbridge.py's QR_FAILURE_TEXT table.</summary>
    private static readonly IReadOnlyDictionary<string, string> QrFailureTextByKind =
        new Dictionary<string, string>
        {
            ["invalid_request"] = "the sign-in request was not usable",
            ["cancelled"] = "the sign-in was cancelled",
            ["transport"] = "the network failed during the sign-in",
            ["rejected"] = "PSN rejected the sign-in",
            ["rate_limited"] = "PSN rate-limited the sign-in",
            ["unavailable"] = "PSN is unavailable",
            ["malformed"] = "PSN's reply could not be read",
            ["declined"] = "the approval was declined on the phone",
            ["verification_required"] = "PSN kept asking for verification until no code was left",
            ["expired"] = "the code expired before it was approved",
            ["layout_changed"] = "Sony's sign-in page changed; the bridge could not read it",
        };

    private readonly ISquadBridge? _bridge;
    private readonly ITokenStore? _tokenStore;

    private readonly AccountHeroState _hero = new();
    private AccountIdentity? _identity;
    private bool _isSignedIn;
    private bool _statusKnown;
    private string _statusMessage;

    private bool _isQrSignInActive;
    private QrSignInStep _qrStep = QrSignInStep.Idle;
    private string? _qrUserCode;
    private Uri? _qrApprovalUrl;
    private string _qrStatusMessage;

    /// <summary>
    /// Bumped by every call that should invalidate an in-flight
    /// <see cref="StartQrSignInAsync"/> or <see cref="PollQrStateAsync"/>
    /// bridge call (a new start, a sign-out): when the awaited call returns,
    /// a mismatch means something else already moved QR state on, so the
    /// stale result is dropped instead of clobbering newer state.
    /// </summary>
    private int _qrGeneration;
    private readonly SemaphoreSlim _qrGate = new(1, 1);

    public AccountViewModel(ISquadBridge? bridge, ITokenStore? tokenStore = null)
    {
        _bridge = bridge;
        _tokenStore = tokenStore;
        IsBridgeAvailable = bridge is not null;
        _isSignedIn = SafeIsSignedIn();
        _statusMessage = BuildStatusMessage();
        _qrStatusMessage = BuildQrIdleMessage();
    }

    public bool IsBridgeAvailable { get; }
    // Affirmative parsed bridge snapshot; constructor fallbacks are not proof.
    public bool StatusKnown { get=>_statusKnown; private set=>Set(ref _statusKnown,value); }

    public bool IsSignedIn
    {
        get => _isSignedIn;
        private set => Set(ref _isSignedIn, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => Set(ref _statusMessage, value);
    }

    public AccountIdentity? Identity { get => _identity; private set => Set(ref _identity, value); }

    public bool CanSignOut => IsBridgeAvailable && IsSignedIn;

    /// <summary>True while a QR/code-approval exchange is running on the bridge; drives the UI's poll timer.</summary>
    public bool IsQrSignInActive
    {
        get => _isQrSignInActive;
        private set => Set(ref _isQrSignInActive, value);
    }

    public QrSignInStep QrStep
    {
        get => _qrStep;
        private set => Set(ref _qrStep, value);
    }

    /// <summary>The six-digit code to show the person signing in; set only while awaiting approval.</summary>
    public string? QrUserCode
    {
        get => _qrUserCode;
        private set => Set(ref _qrUserCode, value);
    }

    /// <summary>
    /// The approval URL to offer opening in the system browser; null unless
    /// the native snapshot's approval_url passed strict https/host
    /// validation (see <see cref="AllowedQrApprovalHosts"/>), so a UI never
    /// needs to re-check it before acting on an explicit "open" click.
    /// </summary>
    public Uri? QrApprovalUrl
    {
        get => _qrApprovalUrl;
        private set => Set(ref _qrApprovalUrl, value);
    }

    public string QrStatusMessage
    {
        get => _qrStatusMessage;
        private set => Set(ref _qrStatusMessage, value);
    }

    public bool CanStartQrSignIn => IsBridgeAvailable && !IsQrSignInActive;

    public bool CanCancelQrSignIn => IsBridgeAvailable && IsQrSignInActive;

    public bool CanOpenQrApprovalUrl => IsQrSignInActive && QrStep == QrSignInStep.AwaitingApproval && QrApprovalUrl is not null;

    /// <summary>
    /// Applies a status_json snapshot (from <see cref="ISquadBridge"/>'s
    /// status callback, or a manual <see cref="RefreshAsync"/>). Ignores
    /// anything that is not a well-formed object with a boolean "signed_in"
    /// field, leaving the last known state untouched rather than throwing.
    /// The account hero may also display a provider-reported self participant
    /// identity in the existing status snapshot; no separate profile lookup.
    /// </summary>
    public void ApplyStatusJson(string? statusJson)
    {
        using JsonDocument? document = TryParseBridgeStatus(statusJson);
        if (document is null || !IsBool(document.RootElement, "signed_in"))
        {
            StatusKnown=false;
            _hero.Clear(); Identity = null;
            IsSignedIn = false;
            StatusMessage = "Bridge loaded; account status unavailable.";
            return;
        }
        bool signedIn = GetBoolOrDefault(document.RootElement, "signed_in");
        _hero.Observe(document.RootElement, signedIn);
        Identity = _hero.Identity;
        IsSignedIn = signedIn;
        StatusMessage = BuildStatusMessage();
        StatusKnown=true;
    }

    public async Task RefreshAsync()
    {
        if (_bridge is null) return;
        string? status = await Task.Run(() => { try { return _bridge.StatusJson(); } catch (Exception) { return null; } });
        ApplyStatusJson(status);
    }

    public async Task SignOutAsync()
    {
        if (_bridge is null)
        {
            return;
        }
        await CancelQrSignInAsync();
        ISquadBridge bridge = _bridge;
        await Task.Run(() =>
        {
            try
            {
                bridge.SignOut();
            }
            catch (Exception)
            {
                // Best-effort: even if the native call misbehaves, still
                // clear local state and the persisted token below rather
                // than leaving the UI claiming a stale signed-in status.
            }
        }).ConfigureAwait(true);
        StatusKnown=false; // local sign-out fallback is not fresh bridge proof
        _hero.Clear(); Identity = null;
        IsSignedIn = false;
        ClearStoredTokens();
        StatusMessage = BuildStatusMessage();
    }

    public async Task StartQrSignInAsync()
    {
        if (_bridge is null || !CanStartQrSignIn) return;
        int generation = ++_qrGeneration;
        _hero.Clear(); Identity = null;
        IsQrSignInActive = true;
        QrStep = QrSignInStep.Preparing;
        ClearQrDisplay();
        QrStatusMessage = "Preparing approval…";
        await _qrGate.WaitAsync();
        try
        {
            if (generation != _qrGeneration) return;
            SquadBridgeError result = await Task.Run(() => _bridge.QrSignInStart());
            if (generation != _qrGeneration) return;
            if (!result.IsOk()) FinishQr(QrSignInStep.Failed, "Could not start approval: " + result.ToErrorText());
        }
        catch (Exception) { if (generation == _qrGeneration) FinishQr(QrSignInStep.Failed, "Could not start approval."); }
        finally { _qrGate.Release(); }
    }

    public async Task PollQrStateAsync()
    {
        if (_bridge is null || !IsQrSignInActive || !_qrGate.Wait(0)) return;
        int generation = _qrGeneration;
        try
        {
            SquadBridgeJsonResult result = await Task.Run(_bridge.QrState);
            if (generation != _qrGeneration) return;
            using JsonDocument? document = result.Error.IsOk() ? TryParseObject(result.Json) : null;
            if (document is null)
            {
                ClearQrDisplay();
                QrStatusMessage = "Approval status unavailable. Retry or cancel.";
                return;
            }
            JsonElement root = document.RootElement;
            string step = GetStringOrEmpty(root, "step");
            bool active = GetBoolOrDefault(root, "active");
            if (step == "signed_in")
            {
                FinishQr(QrSignInStep.SignedIn, "Approval completed.");
                await RefreshAsync();
                return;
            }
            if (step == "failed")
            {
                string failure = GetStringOrEmpty(root, "failure");
                FinishQr(QrSignInStep.Failed, QrFailureTextByKind.TryGetValue(failure, out string? text) ? text : "Approval failed.");
                return;
            }
            if (!active && step != "preparing")
            {
                FinishQr(QrSignInStep.Failed, "Approval ended. Please try again.");
                return;
            }
            ClearQrDisplay();
            if (step == "awaiting_approval" && active)
            {
                QrStep = QrSignInStep.AwaitingApproval;
                long expires = GetInt64OrDefault(root, "expires_at");
                if (expires > 0 && expires <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                {
                    QrStatusMessage = "Code expired; waiting for a replacement or cancel.";
                    return;
                }
                string code = GetStringOrEmpty(root, "user_code");
                QrUserCode = code.Length == 6 && code.All(c => c >= '0' && c <= '9') ? code : null;
                QrApprovalUrl = ValidateApprovalUri(GetStringOrEmpty(root, "approval_url"));
                QrStatusMessage = QrApprovalUrl is null ? "Approval URL unavailable or invalid." : "Open the approval page and approve Device found.";
            }
            else if (step == "signing_in")
            {
                QrStep = QrSignInStep.SigningIn;
                QrStatusMessage = "Completing approval…";
            }
            else
            {
                QrStep = QrSignInStep.Preparing;
                QrStatusMessage = "Preparing approval…";
            }
        }
        catch (Exception)
        {
            if (generation == _qrGeneration) { ClearQrDisplay(); QrStatusMessage = "Approval status unavailable. Retry or cancel."; }
        }
        finally { _qrGate.Release(); }
    }

    public async Task CancelQrSignInAsync()
    {
        if (_bridge is null || !IsQrSignInActive) return;
        ++_qrGeneration;
        FinishQr(QrSignInStep.Idle, "Approval cancelled.");
        await _qrGate.WaitAsync();
        try { await Task.Run(_bridge.QrSignInCancel); }
        catch (Exception) { QrStatusMessage = "Could not confirm cancellation. Try again after restarting."; }
        finally { _qrGate.Release(); }
    }

    private static Uri? ValidateApprovalUri(string input)
    {
        if (!Uri.TryCreate(input, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
            !AllowedQrApprovalHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase)) return null;
        return uri;
    }

    private void ClearQrDisplay() { QrUserCode = null; QrApprovalUrl = null; }
    private void FinishQr(QrSignInStep step, string message)
    {
        ClearQrDisplay();
        QrStep = step;
        IsQrSignInActive = false;
        QrStatusMessage = message;
    }
    private string BuildQrIdleMessage() => IsBridgeAvailable ? "Start approval when ready." : "Bridge unavailable.";

    /// <summary>Wipes any persisted token material without requiring the bridge; used by the Settings page.</summary>
    public void ClearStoredTokens() => _tokenStore?.Clear();

    private bool SafeIsSignedIn()
    {
        try
        {
            return _bridge?.IsSignedIn() ?? false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private string BuildStatusMessage()
    {
        if (!IsBridgeAvailable)
        {
            return "Bridge unavailable: sign-in state cannot be checked.";
        }
        return IsSignedIn ? "Signed in." : "Signed out.";
    }
}
