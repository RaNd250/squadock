# Squadock changelog

## 2027.1.13.0 — Windows consolidated QA candidate (unreleased, unsigned)

- Retain the published Beta 6 chat, party, voice, account, startup checks, installer finish options and support link without changing the existing native PSN bridge.
- Add a separate disabled-by-default verified-beta automatic-update setting, clearly unavailable without independently trusted release key, protected enrollment and qualified interactive update/recovery. The normal read-only startup check and manual GitHub release page remain available. No automatic download, installation, forced restart, production key or enrollment is enabled in the normal candidate.
- Protected updater development and disposable fixture evidence remain in draft PR #43. Hosted build/installer tests are offline and synthetic; actual ordinary-UAC upgrade/recovery acceptance remains outstanding. This candidate is not a public release or a replacement for published Beta 6.

## 2027.1.12.0 — [Windows Beta 6 (published, unsigned)](https://github.com/RaNd250/squadock/releases/tag/v2027.1.12.0-beta.6)

- Reorganize existing PSN conversations in a compact grouped/direct sidebar, selected-message timeline with real sender/timestamps and provider avatars, and separate active voice-party controls. Preserve selected thread, draft and bounded in-memory history through tab switches; refresh only while the chat view is visible, back off on failures and never automatically resend. Sign-out/account changes clear the cache.
- Add optional Launch with Windows to the installed app Settings and a separate unchecked installer Finish option for the original normal user. Existing one-time Launch Squadock remains available; portable/unverified or conflicting startup registrations are never overwritten.
- Add an optional Support Squadock link to Settings → About & support. Opens the project’s public Buy Me a Coffee page only when clicked; no in-app payments, startup prompts or paid features.

## 2027.1.11.0 — [Windows Beta 5 (published, unsigned)](https://github.com/RaNd250/squadock/releases/tag/v2027.1.11.0-beta.5)

- Check public Windows releases (including betas) asynchronously at startup by default. Display a dismissible notice and open only the verified canonical GitHub release page when explicitly clicked. Persist opt-out in Settings; do not make a startup request when disabled. No asset downloads, silent installations or untrusted updates; signed stable staging remains independently gated.
- Keep the existing selected Launch Squadock checkbox on the installer completion page; automatic launch still requires verified unelevated original-user context and never runs from silent setup.

## macOS — Apple Silicon development beta/preview (unreleased)

- Development foundation available for review in [draft PR #33](https://github.com/RaNd250/squadock/pull/33); shared managed core, responsive Avalonia desktop shell, Keychain/CoreAudio adapters and relocated ARM64 app bundle. [Offline CI passed](https://github.com/RaNd250/squadock/actions/runs/53241888909). No public macOS download, live PSN login or voice/chat support yet. Physical Mac QA, secure transport, signing and notarization remain pending. Windows releases are unchanged.

## 2027.1.10.0 — [Windows Beta 4 (published, unsigned)](https://github.com/RaNd250/squadock/releases/tag/v2027.1.10.0-beta.4)

- Use the **Squadock** spelling consistently for the visible app, installer, executable, Start Menu, artifact filenames and new release metadata. Previous release assets and compatibility identifiers remain unchanged.
- Machine-wide setup migrates the previously registered `%ProgramFiles%\SquadDock` install to `%ProgramFiles%\Squadock`, using the verified prior uninstaller and refusing unexpected paths, running clients or unsafe registration. Unrelated files and user data survive. Local non-secret history, logs and startup-update preference migrate once on normal startup to `%LOCALAPPDATA%\Squadock`; conflicts preserve legacy data and are reported in Settings. Credentials are not moved.
- More compact responsive account and party layout, avatar rendering from existing verified provider fields and initial fallback, improved approval/status visibility, numbered party/friends lists and scrollable voice controls.
- Optional existing PSN direct/group text conversations are supplied by the reviewed native bridge. Foreground explicit refresh/select/read/send only; no automatic retry, background polling, persistent message history or voice-party-to-text inference. Real-account messaging acceptance is still required.
- Offline changed-file delta planning foundation only; automatic patch installation or unsigned updates remain unavailable. New stable signed assets must use the exact one-d name; earlier released beta bytes are not modified.

## 2027.1.9.0 — [Windows Beta 3 (published, unsigned)](https://github.com/RaNd250/squadock/releases/tag/v2027.1.9.0-beta.3)

- Update GitHub release checks, support links and verified native-bundle retrieval to the canonical repository at RaNd250/squadock. The app branding remains SquadDock; prior release assets and tags are unchanged. Existing 1.8 and earlier builds may report an update check error because the old GitHub endpoint redirects; use the official repository Releases page for a manual download. The updater continues to reject redirects on its metadata endpoint and requires exact canonical asset and manifest identity. Automatic installation remains disabled until signing trust is configured.

## 2027.1.8.0 — [Windows Beta 2 (published, unsigned)](https://github.com/RaNd250/squadock/releases/tag/v2027.1.8.0-beta.2)

- Retire the obsolete Python/Tk offline prototype and old package entrypoints from the active source tree and build workflows. C#/WinUI is the only supported Windows client; preserve historical attribution, repository history and all active native/C# tests/licenses.

- Interactive x64 Program Files setup now offers **Launch SquadDock** on its completion page (selected by default; uncheck to finish without launch). Selected launch starts the installed app only after file installation completes and its actual original-user token is verified unelevated; otherwise it asks the user to open the Start Menu normally. Silent setup never launches the app. The installer now requests administrator elevation only for machine-wide installation; it creates a clearly named SquadDock (Windows) Start Menu shortcut and preserves user-local data and unrelated old installs. Current local and cross-session maintenance safeguards remain fail-closed.

## 2027.1.7.0 — [Windows Beta 1 (published, unsigned)](https://github.com/RaNd250/squadock/releases/tag/v2027.1.7.0-beta.1)

- A separate per-user unsigned Windows beta setup is prepared alongside the portable ZIP, with a Start Menu entry, uninstall registration and running-client safety gate. Setup verification on the disposable Windows runner is required before distribution. Uninstall preserves settings, local logs and recordings.

- Account displays cached signed-in PSN identity and available avatar, with a truthful fallback if the bridge lacks profile details. Following successful approval initiated in the app, Party & Friends opens once.

- Optional per-session debug diagnostics (default off) record typed local action outcomes, bridge/account/party state changes and sanitized errors. Rotate the active JSON-lines log before 10 MiB and retain at most three ZIP archives; manual clear and no uploads.
- Settings offers a read-only GitHub stable release check and optional local startup check, disabled by default. No PSN data is sent and no installer is downloaded or run.
- Update staging foundation requires an independently signed manifest, verified installer hash, pinned publisher/Authenticode trust and explicit consent. Installation remains disabled pending signing and Windows restart/rollback QA.
- Right-click a friend (or use their row action button) to confirm one invitation to the current verified party. The same existing invite action is used; stale party or friend changes cancel rather than redirect the invitation.
- Optional **Voice record** captures only incoming party PCM already submitted to active local playback, not the microphone or system audio, and requires explicit confirmation that all participants agree. A visible indicator and Stop control remain in the window, with a tray recording tooltip. Reported roster/party changes, leave, sign-out, speaker mute/zero/stop/error and window closure or X-to-tray stop and finalize the recording. Files are local 48 kHz mono PCM16 WAV in Windows Documents/Sound recordings, with unique `Squadock_<timestamp>.wav` filenames; the app does not upload or auto-delete them. Actual Windows device and party audio validation remains pending.

## 2027.1.6.0 — Windows QA (draft, unsigned)

- Current party and participant roster share one card, with voice controls alongside at wide widths and stacked at compact widths. Original navy/gray colors, system light/dark support and clearer mic/speaking states.
- Party playback opens unmuted once after an explicit successful create, join or accepted party invitation and a confirmed live status. Mic capture still requires a separate explicit choice. Manual stop/mute and disconnect are respected. Whole-party local playback volume is adjustable.
- Member actions include copying the existing PSN online ID and truthful provider-reported mic status. No invented provider profile links, aliases, party name/rename, or individual local mute/volume: these are not exposed by the current pinned bridge.
- App-owned acrylic roster overlay with adjustable background tint and highlighted speaking members; Windows can fall back to solid color. No game injection or exclusive fullscreen guarantee.
- Settings includes latest 200 local action/result history entries with timestamps and explicit clear. Only typed action/result/count fields are stored; no account or party IDs, friend names, tokens, messages or voice.
- The already working native login/invite/voice implementation is unchanged. User live verification of this new build is still required; no release or signing.

## 2027.1.5.0 — Windows QA

- Fixed the pinned native legacy malformed status output at the C# boundary, confirmed party ID/gating, explicit multi-select friend invitations, and responsive Party & Friends layout.
- User subsequently verified real PSN login, creating a party, sending an invitation, the other participant joining and talking, receiving an invitation, joining that party and talking. This is a user live test, not an automated live service test.
- Avatar URLs are used only if provided by the bridge and validated; initials/online ID are fallback when unavailable. Actual provider avatar availability was not confirmed.

Session material remains in memory. Restart persistence, expiry-aware renewal and reauthentication are pending a supported session persistence/renewal interface in the existing bridge. The app is independent and unofficial.
