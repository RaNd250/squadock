// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace SquadDock.Core.Updates;

public enum PortableApplyPhase
{
    Prepared,MoveOldIntent,OldMoved,PublishIntent,TargetPublished,HealthVerified,
    Completed,RollbackIntent,TargetQuarantined,RestoreOldIntent,RolledBack
}
public enum PortableTreeSlot { App,PreparedTarget,Previous,RejectedTarget }
public enum PortableHealthResult { Healthy,FailedAndStopped,Unconfirmed }
public enum PortableApplyResult { Completed,RolledBack,NeedsInspection,Blocked }

/// <summary>Exact previously measured and authenticated full directory identity.
/// These records are not a trust boundary against a compromised normal account;
/// native adapter must reverify full tree and immutable release at every gate.</summary>
public sealed record PortableApplyJournal(Guid TransactionId,long Revision,PortablePayloadProof Baseline,
    PortablePayloadProof Target,PortableApplyPhase Phase,string ReviewedReleaseNotes="")
{
    public static PortableApplyJournal Prepare(Guid id,PortablePayloadProof baseline,PortablePayloadProof target,string reviewedReleaseNotes="")
    {
        var record=new PortableApplyJournal(id,0,baseline,target,PortableApplyPhase.Prepared,reviewedReleaseNotes);record.Validate();return record;
    }
    [JsonIgnore] public string ReviewNotesSha256=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ReviewedReleaseNotes))).ToLowerInvariant();
    internal void Validate()
    {
        Baseline.Validate();Target.Validate();
        if(TransactionId==Guid.Empty||Revision is <0 or >32||!Enum.IsDefined(Phase)||!InteractiveUpdateClient.AreCanonicalReviewNotes(ReviewedReleaseNotes)||
            GitHubUpdate.ParseVersion(Target.Release.Version)<=GitHubUpdate.ParseVersion(Baseline.Release.Version)||
            Target.Release.ReleaseId==Baseline.Release.ReleaseId||Target.Release.AssetId==Baseline.Release.AssetId)
            throw new InvalidDataException("Invalid portable transaction identity.");
    }
    internal PortableApplyJournal Next(PortableApplyPhase next)
    {
        if(!Allowed(Phase,next))throw new InvalidOperationException("Invalid portable transaction phase.");
        var result=this with{Revision=checked(Revision+1),Phase=next};result.Validate();return result;
    }
    internal static bool Allowed(PortableApplyPhase old,PortableApplyPhase next)=>(old,next) switch
    {
        (PortableApplyPhase.Prepared,PortableApplyPhase.MoveOldIntent) or
        (PortableApplyPhase.MoveOldIntent,PortableApplyPhase.OldMoved) or
        (PortableApplyPhase.OldMoved,PortableApplyPhase.PublishIntent) or
        (PortableApplyPhase.PublishIntent,PortableApplyPhase.TargetPublished) or
        (PortableApplyPhase.TargetPublished,PortableApplyPhase.HealthVerified) or
        (PortableApplyPhase.HealthVerified,PortableApplyPhase.Completed) or
        (PortableApplyPhase.TargetPublished,PortableApplyPhase.RollbackIntent) or
        (PortableApplyPhase.RollbackIntent,PortableApplyPhase.TargetQuarantined) or
        (PortableApplyPhase.TargetQuarantined,PortableApplyPhase.RestoreOldIntent) or
        (PortableApplyPhase.RestoreOldIntent,PortableApplyPhase.RolledBack) =>true,
        _=>false
    };
    public bool Terminal=>Phase is PortableApplyPhase.Completed or PortableApplyPhase.RolledBack;
    public PortablePayloadProof? StartupIdentity=>Phase switch{PortableApplyPhase.Completed=>Target,PortableApplyPhase.RolledBack=>Baseline,_=>null};
}

/// <summary>Canonical bounded transaction bytes. A native normal-user store
/// must durably flush/atomically replace, compare exact prior record, retain
/// previous versions and block startup on missing/torn/pending state.</summary>
public static class PortableApplyJournalCodec
{
    // 4096 UTF-16 code units can occupy 24 KiB canonical escaped JSON.
    public const int MaxBytes=64*1024;
    private static readonly JsonSerializerOptions Options=new(){MaxDepth=5,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    public static byte[] Encode(PortableApplyJournal journal)
    {
        journal.Validate();var bytes=JsonSerializer.SerializeToUtf8Bytes(journal,Options);
        if(bytes.Length>MaxBytes)throw new InvalidDataException("Portable journal exceeds bounds.");return bytes;
    }
    public static PortableApplyJournal Decode(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <1 or >MaxBytes)throw new InvalidDataException("Portable journal size invalid.");
        try
        {
            var j=JsonSerializer.Deserialize<PortableApplyJournal>(bytes,Options)??throw new InvalidDataException("Portable journal missing.");
            if(!bytes.SequenceEqual(Encode(j)))throw new InvalidDataException("Noncanonical portable journal.");
            return j;
        }
        catch(Exception ex)when(ex is JsonException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        {throw new InvalidDataException("Invalid portable journal.",ex);}
    }
}

/// <summary>Only fixed role names; never caller paths or recursive deletion.
/// The independent normal-user maintenance process holds actual idle/startup
/// exclusion, positive ordinary file/directory identity, exact verified trees,
/// and durable journal throughout. Rename is same-volume, create-new and
/// independently verified afterward. No elevated or executable path here.</summary>
public interface IPortableDirectoryApplyStore
{
    PortableApplyJournal ReadJournal();
    void CommitJournal(PortableApplyJournal expected,PortableApplyJournal next);
    bool VerifyIdleMaintenance();
    bool VerifyTree(PortableTreeSlot slot,PortablePayloadProof exact,CancellationToken ct);
    bool PositivelyAbsent(PortableTreeSlot slot);
    void RenameExact(PortableTreeSlot source,PortableTreeSlot destination,PortablePayloadProof exact,CancellationToken ct);
    Task<PortableHealthResult> VerifyPublishedNormalHealthAsync(PortablePayloadProof exact,CancellationToken ct);
}

/// <summary>Complete-directory transaction orchestration. Each move is a
/// same-volume atomic rename, but the TWO moves are not one atomic transaction.
/// Durable phase intention before every move; missing/uncertain state blocks
/// startup, retains both versions, requires explicit independent inspection.
/// Only exact already-verified baseline rollback after observed stopped failed
/// health is permitted. No automatic retry, arbitrary rollback or file deletion.</summary>
public sealed class PortableDirectoryTransaction(IPortableDirectoryApplyStore store)
{
    private readonly SemaphoreSlim _single=new(1,1);
    public async Task<PortableApplyResult> ApplyPreparedAsync(PortableApplyJournal reviewed,bool explicitApproval,CancellationToken ct=default)
    {
        if(!explicitApproval||reviewed.Phase!=PortableApplyPhase.Prepared||ct.IsCancellationRequested||
            !await _single.WaitAsync(0,CancellationToken.None).ConfigureAwait(false))return PortableApplyResult.Blocked;
        bool started=false;
        try
        {
            reviewed.Validate();var head=store.ReadJournal();
            void Require(PortableApplyJournal exact)
            {
                ct.ThrowIfCancellationRequested();
                if(store.ReadJournal()!=exact||!store.VerifyIdleMaintenance())throw new UnauthorizedAccessException("Portable transaction or maintenance changed.");
            }
            void Tree(PortableTreeSlot slot,PortablePayloadProof exact)
            {
                if(!store.VerifyTree(slot,exact,ct))throw new InvalidDataException("Portable tree closure/identity differs.");
            }
            void Absent(PortableTreeSlot slot)
            {
                if(!store.PositivelyAbsent(slot))throw new InvalidDataException("Unexpected existing portable transaction slot.");
            }
            void Commit(PortableApplyPhase phase)
            {
                Require(head);var next=head.Next(phase);started=true;store.CommitJournal(head,next);
                if(store.ReadJournal()!=next)throw new IOException("Portable phase commit not durably confirmed.");head=next;
            }
            if(head!=reviewed)return PortableApplyResult.Blocked;
            Require(head);Tree(PortableTreeSlot.App,head.Baseline);Tree(PortableTreeSlot.PreparedTarget,head.Target);
            Absent(PortableTreeSlot.Previous);Absent(PortableTreeSlot.RejectedTarget);
            Commit(PortableApplyPhase.MoveOldIntent);
            Tree(PortableTreeSlot.App,head.Baseline);Absent(PortableTreeSlot.Previous);Require(head);
            store.RenameExact(PortableTreeSlot.App,PortableTreeSlot.Previous,head.Baseline,ct);
            Absent(PortableTreeSlot.App);Tree(PortableTreeSlot.Previous,head.Baseline);Commit(PortableApplyPhase.OldMoved);
            Tree(PortableTreeSlot.PreparedTarget,head.Target);Commit(PortableApplyPhase.PublishIntent);
            Absent(PortableTreeSlot.App);Tree(PortableTreeSlot.PreparedTarget,head.Target);Require(head);
            store.RenameExact(PortableTreeSlot.PreparedTarget,PortableTreeSlot.App,head.Target,ct);
            Absent(PortableTreeSlot.PreparedTarget);Tree(PortableTreeSlot.App,head.Target);Tree(PortableTreeSlot.Previous,head.Baseline);
            Commit(PortableApplyPhase.TargetPublished);
            var health=await store.VerifyPublishedNormalHealthAsync(head.Target,ct).ConfigureAwait(false);
            if(health==PortableHealthResult.Unconfirmed)return PortableApplyResult.NeedsInspection;
            Require(head);Tree(PortableTreeSlot.App,head.Target);Tree(PortableTreeSlot.Previous,head.Baseline);
            if(health==PortableHealthResult.Healthy)
            {
                Commit(PortableApplyPhase.HealthVerified);Tree(PortableTreeSlot.App,head.Target);
                Commit(PortableApplyPhase.Completed);return PortableApplyResult.Completed;
            }
            if(health!=PortableHealthResult.FailedAndStopped)return PortableApplyResult.NeedsInspection;
            // Only a known stopped failed health check of the exact newly
            // published target permits rollback to the recorded exact baseline.
            Commit(PortableApplyPhase.RollbackIntent);
            Absent(PortableTreeSlot.RejectedTarget);Tree(PortableTreeSlot.App,head.Target);Require(head);
            store.RenameExact(PortableTreeSlot.App,PortableTreeSlot.RejectedTarget,head.Target,ct);
            Absent(PortableTreeSlot.App);Tree(PortableTreeSlot.RejectedTarget,head.Target);
            Commit(PortableApplyPhase.TargetQuarantined);Commit(PortableApplyPhase.RestoreOldIntent);
            Tree(PortableTreeSlot.Previous,head.Baseline);Absent(PortableTreeSlot.App);Require(head);
            store.RenameExact(PortableTreeSlot.Previous,PortableTreeSlot.App,head.Baseline,ct);
            Tree(PortableTreeSlot.App,head.Baseline);Absent(PortableTreeSlot.Previous);
            Commit(PortableApplyPhase.RolledBack);return PortableApplyResult.RolledBack;
        }
        catch(Exception)
        { return started?PortableApplyResult.NeedsInspection:PortableApplyResult.Blocked; }
        finally{_single.Release();}
    }

    /// <summary>No restart or recovery action. A startup decision uses only
    /// terminal exact closure and the absence of maintenance. Any interruption
    /// or unknown journal must be independently inspected, not auto-replayed.</summary>
    public static bool MayStart(PortableApplyJournal journal,PortablePayloadProof actuallyVerifiedApp,bool maintenanceActive)
    {
        try{journal.Validate();return !maintenanceActive&&journal.StartupIdentity==actuallyVerifiedApp;}
        catch(Exception){return false;}
    }
}
