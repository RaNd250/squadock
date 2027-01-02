// QA-only exact copy of production token query. Run script verifies source parity before execution.
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Principal;
namespace SquadDock.Windows;
internal static class Program
{
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, out int elevation, int informationLength, out int returnedLength);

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

}
