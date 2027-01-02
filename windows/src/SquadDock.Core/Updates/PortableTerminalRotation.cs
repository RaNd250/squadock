// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Immutable;

namespace SquadDock.Core.Updates;

public sealed record PortableRetainedTree(string Name,PortablePayloadProof Proof);

/// <summary>Pure prospective rotation state. Existing native V1 root remains
/// first-update-only until durable ledger storage and exact retained-tree
/// verification are qualified. No paths, deletes, cleanup, execution or trust
/// enrollment. All retained proof and every attempted version are bound.
/// A normal-owner account is not a boundary against its own compromise.</summary>
public sealed record PortableTerminalRotation(PortableStartupAnchor FirstTerminalAnchor,
    PortablePayloadProof EnrolledBaseline,ImmutableArray<PortableApplyJournal> TerminalHistory,
    PortableApplyJournal? Pending)
{
    public const int MaxRetainedTrees=3;
    public PortablePayloadProof Current=>TerminalHistory[^1].StartupIdentity!;
    public static PortableTerminalRotation Begin(PortableStartupAnchor anchor,PortablePayloadProof receipt,
        PortableApplyJournal terminal,IReadOnlyCollection<PortableRetainedTree> actuallyVerifiedRetained,
        PortablePayloadProof actuallyVerifiedApp,bool maintenanceActive)
    {
        if(!anchor.MayStart(receipt,terminal,false,actuallyVerifiedApp,maintenanceActive))
            throw new InvalidOperationException("Exact prior terminal anchor/receipt/app evidence required.");
        var state=new PortableTerminalRotation(anchor,receipt,[terminal],null);
        state.Validate();state.RequireObserved(actuallyVerifiedRetained,actuallyVerifiedApp);
        return state;
    }
    public PortableTerminalRotation Prepare(PortableApplyJournal prepared,IReadOnlyCollection<PortableRetainedTree> actuallyVerifiedRetained,
        PortablePayloadProof actuallyVerifiedApp,bool explicitApproval,bool maintenanceActive)
    {
        Validate();
        if(!explicitApproval||maintenanceActive||Pending is not null||TerminalHistory.Length>=MaxRetainedTrees)
            throw new InvalidOperationException("Rotation unavailable: pending, maintenance, consent or retention bound.");
        RequireObserved(actuallyVerifiedRetained,actuallyVerifiedApp);
        CheckNext(prepared);
        return this with{Pending=prepared};
    }
    public PortableTerminalRotation Complete(PortableApplyJournal terminal,IReadOnlyCollection<PortableRetainedTree> actuallyVerifiedRetained,
        PortablePayloadProof actuallyVerifiedApp)
    {
        Validate();CheckTerminal(terminal);
        if(Pending is not {} p||terminal.TransactionId!=p.TransactionId||terminal.Baseline!=p.Baseline||terminal.Target!=p.Target)
            throw new InvalidOperationException("Exact pending transaction required for terminal rotation.");
        var state=this with{TerminalHistory=TerminalHistory.Add(terminal),Pending=null};
        state.Validate();state.RequireObserved(actuallyVerifiedRetained,actuallyVerifiedApp);
        return state;
    }
    public bool MayStart(PortableApplyJournal exactLatestJournal,IReadOnlyCollection<PortableRetainedTree> actuallyVerifiedRetained,
        PortablePayloadProof actuallyVerifiedApp,bool maintenanceActive)
    {
        try
        {
            Validate();
            if(maintenanceActive||Pending is not null||exactLatestJournal!=TerminalHistory[^1])return false;
            RequireObserved(actuallyVerifiedRetained,actuallyVerifiedApp);return true;
        }
        catch(Exception){return false;}
    }
    private void Validate()
    {
        if(TerminalHistory.IsDefaultOrEmpty||TerminalHistory.Length>MaxRetainedTrees)
            throw new InvalidDataException("Retention ledger outside bounds.");
        if(!FirstTerminalAnchor.MayStart(EnrolledBaseline,TerminalHistory[0],false,TerminalHistory[0].StartupIdentity!,false))
            throw new InvalidDataException("Original terminal anchor differs.");
        var current=EnrolledBaseline;Version floor=GitHubUpdate.ParseVersion(current.Release.Version);
        var ids=new HashSet<Guid>();var releaseIds=new HashSet<long>{current.Release.ReleaseId};var assetIds=new HashSet<long>{current.Release.AssetId};
        foreach(var terminal in TerminalHistory)
        {
            CheckTerminal(terminal);RequireDistinct(terminal,current,floor,ids,releaseIds,assetIds);
            current=terminal.StartupIdentity!;floor=GitHubUpdate.ParseVersion(terminal.Target.Release.Version);
        }
        if(Pending is {} p)
        {
            if(TerminalHistory.Length>=MaxRetainedTrees)throw new InvalidDataException("Retention bound exhausted.");
            p.Validate();if(p.Phase!=PortableApplyPhase.Prepared||p.Revision!=0)throw new InvalidDataException("Invalid prepared rotation.");
            RequireDistinct(p,current,floor,ids,releaseIds,assetIds);
        }
    }
    private void CheckNext(PortableApplyJournal prepared)
    {
        prepared.Validate();
        if(prepared.Phase!=PortableApplyPhase.Prepared||prepared.Revision!=0)throw new InvalidDataException("Invalid prepared rotation.");
        var ids=TerminalHistory.Select(x=>x.TransactionId).ToHashSet();
        var releases=TerminalHistory.Select(x=>x.Target.Release.ReleaseId).Append(EnrolledBaseline.Release.ReleaseId).ToHashSet();
        var assets=TerminalHistory.Select(x=>x.Target.Release.AssetId).Append(EnrolledBaseline.Release.AssetId).ToHashSet();
        RequireDistinct(prepared,Current,GitHubUpdate.ParseVersion(TerminalHistory[^1].Target.Release.Version),ids,releases,assets);
    }
    private static void RequireDistinct(PortableApplyJournal j,PortablePayloadProof current,Version floor,HashSet<Guid> ids,HashSet<long> releases,HashSet<long> assets)
    {
        if(j.Baseline!=current||GitHubUpdate.ParseVersion(j.Target.Release.Version)<=floor||!ids.Add(j.TransactionId)||
            !releases.Add(j.Target.Release.ReleaseId)||!assets.Add(j.Target.Release.AssetId))
            throw new InvalidDataException("Rotation baseline, attempted-version floor or immutable identity differs.");
    }
    private static void CheckTerminal(PortableApplyJournal j)
    {
        j.Validate();if(j.Phase==PortableApplyPhase.Completed&&j.Revision==6||j.Phase==PortableApplyPhase.RolledBack&&j.Revision==8)return;
        throw new InvalidDataException("Exact terminal phase/revision required.");
    }
    private void RequireObserved(IReadOnlyCollection<PortableRetainedTree> observed,PortablePayloadProof actual)
    {
        if(Current!=actual||observed.Count!=TerminalHistory.Length||Pending is not null)
            throw new InvalidDataException("Current app or retained closure observation differs.");
        var exact=TerminalHistory.Select(j=>j.Phase==PortableApplyPhase.Completed
            ?new PortableRetainedTree("Previous-"+j.TransactionId.ToString("N"),j.Baseline)
            :new PortableRetainedTree("Rejected-"+j.TransactionId.ToString("N"),j.Target)).ToHashSet();
        if(!exact.SetEquals(observed)||observed.Select(x=>x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=observed.Count)
            throw new InvalidDataException("Unknown, missing or changed retained tree; no cleanup authorized.");
    }
}
