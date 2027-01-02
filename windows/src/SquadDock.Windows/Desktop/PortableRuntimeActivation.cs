// SPDX-License-Identifier: AGPL-3.0-or-later
namespace SquadDock.Windows.Desktop;

/// <summary>Hard-disabled until independently reviewed normal-user portable
/// bootstrap packaging, actual native handoff/restart/rollback qualification and
/// owner-approved release. No current Program Files or portable install apply.</summary>
internal static class PortableRuntimeActivation
{
    internal static bool Enabled=>false;
}
