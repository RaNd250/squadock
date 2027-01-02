// SPDX-License-Identifier: AGPL-3.0-or-later
namespace SquadDock.Windows.Desktop;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!PortableRuntimeActivation.Enabled || !PortableOfflineHealth.ProductionQualified)
            return 5;
        return PortableInteractiveHandoff.RunMaintenanceAsync(args,
            PortableOfflineHealth.ProbeAsync).GetAwaiter().GetResult();
    }
}
