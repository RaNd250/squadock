// SPDX-License-Identifier: AGPL-3.0-or-later
// Exists only in disposable qualification project; production gate remains false.
#if QA_AUTHENTICATED_HANDOFF
namespace SquadDock.Windows.Desktop;
internal static class PortableRuntimeActivation
{
    internal static bool Enabled=>global::Program.HandoffGate();
}
#endif
