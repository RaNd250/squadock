// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Win32.SafeHandles;
using SquadDock.Core.Updates;

namespace SquadDock.Windows.Desktop;

/// <summary>Concrete typed health adapter for PortableFixedApplyStore.
/// Store owns/pins exact closure and all-session maintenance; no caller path,
/// executable or commands accepted. A native test result never enables
/// production dispatch by itself.</summary>
internal static class PortableOfflineHealth
{
    internal static bool ProductionQualified=>false;

    internal static async Task<PortableHealthResult> ProbeAsync(PortableManagedClosure closure,
        Func<SafeProcessHandle?,CancellationToken,bool> boundary,CancellationToken ct=default)
    {
        if(PortableHealthProcess.HasUnconfirmed)return PortableHealthResult.Unconfirmed;
        try
        {
            closure.VerifyFresh(ct);
            bool Reverify(SafeProcessHandle? child,CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                closure.VerifyFresh(token);
                return boundary(child,token);
            }
            if(!Reverify(null,ct))return PortableHealthResult.Unconfirmed;
            foreach(var kind in new[]{PortableHealthProcess.TestKind.Managed,PortableHealthProcess.TestKind.Native})
            {
                var result=await PortableHealthProcess.RunOfflineAsync(closure.ExecutablePath,kind,closure,Reverify,ct).ConfigureAwait(false);
                if(result!=PortableHealthResult.Healthy)return result;
                if(!Reverify(null,ct))return PortableHealthResult.Unconfirmed;
            }
            return PortableHealthResult.Healthy;
        }
        catch(Exception){return PortableHealthResult.Unconfirmed;}
        // Store retains its own lease on Unconfirmed and disposes only after
        // a known drained process tree + independently verified boundary.
    }

    // Only a future explicitly approved post-commit relaunch boundary can
    // invoke this. It must prove durable terminal receipt, released
    // maintenance and exact current closure, with held child exception.
    // No implicit relaunch and no production dispatch in this draft.
    internal static Task<PortableHealthProcess.RelaunchResult> RelaunchApprovedAsync(PortableManagedClosure closure,
        bool explicitApproval,Func<SafeProcessHandle?,CancellationToken,bool> committedBoundary,CancellationToken ct=default)
    {
        if(!explicitApproval)return Task.FromResult(PortableHealthProcess.RelaunchResult.Declined);
        bool Reverify(SafeProcessHandle? child,CancellationToken token)
        {
            closure.VerifyFresh(token);
            return committedBoundary(child,token);
        }
        return PortableHealthProcess.RelaunchApprovedAsync(closure.ExecutablePath,true,closure,Reverify,ct);
    }
}
