# Windows application-file updates (development candidate)

Squadock's requested update flow replaces the application files after an explicit approval for each newer release. It does **not** run the Windows installer again, run silently, overwrite active clients, change a user's settings, or bypass Windows elevation. Published Beta 6 still provides read-only startup checks.

## Trust and approval

The canonical GitHub repository is pinned by owner/name and numeric repository identity. Eligible new archives are exact versioned Windows x64 beta ZIP assets from immutable public releases, with the GitHub-assigned asset identity, authoritative SHA-256 digest and size, resolved immutable tag commit, and canonical HTTPS URL. The client must refuse mismatched, mutable, missing-digest or unsupported artifacts and recheck metadata around download. Release notes are untrusted plain text. The user approves a specific release before download; downloading is not permission to replace files or exit a party. Local verification of the full archive and its complete canonical PACKAGE-FILES.SHA256 inventory is mandatory. GitHub provenance is not Authenticode or an independently signed publisher certificate.

GitHub release immutability must be separately approved and enabled for future eligible public releases. Existing published mutable releases remain manual-download-only. No production key or immutable setting is changed by this development candidate.

## Update scope and transaction

The normal-user portable lane must use a fixed owner-controlled application root distinct from the user profile. The existing settings/log/credential locations remain untouched. Unknown files, reparse points, links, duplicate paths, unsafe archive names, unsupported versions, or missing inventories fail closed. Verify the complete current and next application closures, stage on the same volume, preserve the current app until the new package is ready, and use an explicit second approval and actual idle/voluntary exit. The ordinary update component must be independent of the replaced application tree and fixed to the reviewed update root. No arbitrary caller path or command is permitted.

A directory replacement must preserve a complete verified previous application directory and durable transaction state. If replacement or normal-user offline health fails, restore the previous exact application, or leave explicit recoverable pending evidence without deleting unknown files. Relaunch only the exact verified application as the normal user. All existing existing startup/maintenance gates and voice/recording checks remain in force.

A machine-wide Program Files install needs an independent fixed, separately reviewed update-only component with normal Windows UAC, protected app and rollback paths, and its own exact provenance checks. The user must not be asked to grant privilege to an arbitrary downloaded ZIP or generic shell command. The existing privileged installer-based draft is not enabled or merged into this lane; the new workflow never launches the installer for an update. Until a protected app-file-only replacement is independently qualified, this candidate must not claim Program Files automatic apply is available. If an installed prior build lacks the required package inventory and reviewed fixed component, do not overwrite it; a verified manual bootstrap is needed.

## Acceptance and release

- Offline parser and transfer tests cover exact identity, consent, size/hash, path/duplicate/link and failure handling.
- Hosted normal Windows builds test the actual WinUI entry point, current installer as a distinct initial-install path, and synthetic account/party interactions, not live PSN. Any inert replacement tests must use an expendable owner-controlled temporary root, not Program Files or real profile.
- A successful package build or verified local download does not prove a real independent apply, ordinary UAC, or crash-safe recovery. Do not enable unqualified apply or publish a new release on that basis. No production update feed or releases are changed without consolidated QA and an explicit release decision.
