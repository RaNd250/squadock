// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Principal;
using SquadDock.Windows.Desktop;

namespace SquadDock.Windows;

/// <summary>
/// Custom entry point (DISABLE_XAML_GENERATED_MAIN in the csproj turns off
/// the SDK-generated Main so this one runs instead). `--self-test` is
/// checked before any WinUI/XAML type is touched, so it exits cleanly on a
/// headless CI runner with no interactive desktop or XAML island; only the
/// normal interactive path calls <see cref="Application.Start"/>.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (Array.IndexOf(args, "--self-test-native") >= 0)
        {
            return NativeBridgeSmoke.Run();
        }

        if (Array.IndexOf(args, "--self-test") >= 0)
        {
            return SelfTest.Run();
        }

        // A qualified fixed portable app must verify its enrolled/terminal
        // exact closure before normal startup. Disabled until native qualification;
        // existing Program Files and unrelated portable builds are not adopted.
        if (PortableRuntimeActivation.Enabled && !PortableQualificationPreparation.MayStartFixedPortable()) return 6;

        // A separate unchecked Finish checkbox runs only this narrow registration
        // command as the original user. It never initializes WinUI/PSN or starts
        // capture. Inno may fall back to an elevated token; refuse that path.
        if (Array.IndexOf(args, LoginLaunchRegistration.EnableFromSetupArgument) >= 0)
        {
            // No hidden/headless or service-session registration (or modal dialog).
            if (!Environment.UserInteractive || System.Diagnostics.Process.GetCurrentProcess().SessionId == 0) return 5;
            if (args.Length == 1 && VerifiedUnelevatedToken() && LoginLaunchRegistration.TryEnableFromSetup()) return 0;
            MessageBoxW(IntPtr.Zero,
                "Setup completed, but Launch with Windows was not enabled. The installed app or original normal-user context could not be verified, or an existing startup entry prevented registration. Open Squadock normally from Start and enable Launch Squadock with Windows in Settings if available.",
                "Squadock startup preference not enabled", 0x40);
            return 5;
        }

        // Inno's runasoriginaluser can fall back to an elevated token if
        // Setup itself was explicitly run as administrator. Never run the
        // post-install app/network initialization under that token.
        if (Array.IndexOf(args, "--post-install-launch") >= 0 && !VerifiedUnelevatedToken())
        {
            MessageBoxW(IntPtr.Zero,
                "Setup completed. To open Squadock, choose Squadock (Windows) from the Start Menu normally. The automatic launch was skipped because its original-user token is elevated or could not be verified.",
                "Squadock setup completed", 0x40);
            return 3;
        }

        // A stale login entry must not start a portable, elevated, unapproved or
        // duplicate client. This path remains quiet and does not show sign-in UI.
        bool loginLaunch = Array.IndexOf(args, LoginLaunchRegistration.StartupArgument) >= 0;
        if (loginLaunch && !LoginLaunchRegistration.MayLaunchAtLogin()) return 4;

        // Maintain a process-lifetime marker rather than force-closing active clients.
        // Installer and uninstaller establish their maintenance marker first.
        using var running = new Mutex(false, @"Local\SquadDock.Windows.Running", out bool createdNew);
        if (loginLaunch && !createdNew) return 4;
        if (MaintenanceActive(@"Global\SquadDock.Windows.MachineMaintenance") ||
            MaintenanceActive(@"Global\SquadDock.Windows.Maintenance") || // prior internal QA builds
            MaintenanceActive(@"Local\SquadDock.Windows.Maintenance"))
            return 2;
        ComWrappersSupport.InitializeComWrappers();
        Application.Start(initializationParams =>
        {
            DispatcherQueueSynchronizationContext context = new(DispatcherQueue.GetForCurrentThread());
            System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int elevation, int informationLength, out int returnedLength);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint flags);

    internal static bool VerifiedUnelevatedToken()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return GetTokenInformation(identity.AccessToken, 20 /* TokenElevation */, out int elevated, sizeof(int), out int returned) &&
                returned == sizeof(int) && elevated == 0 &&
                !new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception) { return false; }
    }

    private static bool MaintenanceActive(string name)
    {
        try
        {
            if (!Mutex.TryOpenExisting(name, out var marker)) return false;
            marker.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Elevated machine setup can create a marker inaccessible to a
            // different standard user. Treat access denial as maintenance,
            // not permission to start while app files are being replaced.
            return true;
        }
    }
}
