// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDock.Core.Updates;

public enum PortableStartupPhase { Enrolled,Pending,Completed,RolledBack }
/// <summary>Separate canonical baseline/startup anchor, not a fabricated completed
/// transaction. Normal-user ownership is NOT a security boundary against a
/// compromised account. The fixed host must independently verify actual receipt,
/// exact app tree and native state files, not infer trust from absence alone.</summary>
public sealed record PortableStartupAnchor(Guid InstallId,long Revision,PortableStartupPhase Phase,
    PortablePayloadProof Current,Guid? TransactionId,PortablePayloadProof? TransactionTarget,long? TerminalJournalRevision,string? ReviewedNotesSha256=null)
{
    public static PortableStartupAnchor Enroll(Guid id,PortablePayloadProof exactBaseline)
    {
        var result=new PortableStartupAnchor(id,0,PortableStartupPhase.Enrolled,exactBaseline,null,null,null);result.Validate();return result;
    }
    public PortableStartupAnchor Prepare(PortableApplyJournal prepared)
    {
        Validate();prepared.Validate();
        if(Phase!=PortableStartupPhase.Enrolled||prepared.Phase!=PortableApplyPhase.Prepared||prepared.Revision!=0||prepared.Baseline!=Current)
            throw new InvalidOperationException("Exact enrolled baseline must precede new prepared portable transaction.");
        var result=this with{Revision=checked(Revision+1),Phase=PortableStartupPhase.Pending,TransactionId=prepared.TransactionId,TransactionTarget=prepared.Target,ReviewedNotesSha256=prepared.ReviewNotesSha256};result.Validate();return result;
    }
    public PortableStartupAnchor Complete(PortableApplyJournal terminal)
    {
        Validate();terminal.Validate();
        if(Phase!=PortableStartupPhase.Pending||!MatchesPending(terminal)||!terminal.Terminal||terminal.StartupIdentity is not {} current)
            throw new InvalidOperationException("Exact pending portable transaction required before anchor finalization.");
        var result=this with{Revision=checked(Revision+1),Phase=terminal.Phase==PortableApplyPhase.Completed?PortableStartupPhase.Completed:PortableStartupPhase.RolledBack,
            Current=current,TerminalJournalRevision=terminal.Revision};result.Validate();return result;
    }
    public bool MatchesPending(PortableApplyJournal journal)=>Phase==PortableStartupPhase.Pending&&TransactionId==journal.TransactionId&&
        TransactionTarget==journal.Target&&Current==journal.Baseline&&ReviewedNotesSha256==journal.ReviewNotesSha256;
    internal void Validate()
    {
        Current.Validate();
        if(InstallId==Guid.Empty||Revision is <0 or >2||!Enum.IsDefined(Phase))throw new InvalidDataException("Invalid portable startup anchor.");
        if(Phase==PortableStartupPhase.Enrolled)
        {
            if(Revision!=0||TransactionId is not null||TransactionTarget is not null||TerminalJournalRevision is not null||ReviewedNotesSha256 is not null)
                throw new InvalidDataException("Invalid enrolled baseline startup anchor.");
            return;
        }
        if(TransactionId is null||TransactionId==Guid.Empty||TransactionTarget is null||ReviewedNotesSha256 is not {Length:64}||!ReviewedNotesSha256.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'))throw new InvalidDataException("Missing portable transaction anchor.");
        TransactionTarget.Validate();
        if(Phase==PortableStartupPhase.Pending)
        {
            if(Revision!=1||TerminalJournalRevision is not null||GitHubUpdate.ParseVersion(TransactionTarget.Release.Version)<=GitHubUpdate.ParseVersion(Current.Release.Version))
                throw new InvalidDataException("Invalid pending portable startup anchor.");
        }
        else if(Revision!=2||TerminalJournalRevision is null or <1 or >32||Phase==PortableStartupPhase.Completed&&Current!=TransactionTarget||
            Phase==PortableStartupPhase.RolledBack&&GitHubUpdate.ParseVersion(Current.Release.Version)>=GitHubUpdate.ParseVersion(TransactionTarget.Release.Version))
            throw new InvalidDataException("Invalid terminal portable startup anchor.");
    }
    public bool MayStart(PortablePayloadProof enrolledReceiptBaseline,PortableApplyJournal? exactJournal,bool journalPositivelyAbsent,
        PortablePayloadProof actuallyVerifiedApp,bool maintenanceActive)
    {
        try
        {
            Validate();enrolledReceiptBaseline.Validate();actuallyVerifiedApp.Validate();
            if(maintenanceActive||Current!=actuallyVerifiedApp||Phase==PortableStartupPhase.Pending)return false;
            if(Phase==PortableStartupPhase.Enrolled)
                return Current==enrolledReceiptBaseline&&exactJournal is null&&journalPositivelyAbsent;
            if(journalPositivelyAbsent||exactJournal is null)return false;
            exactJournal.Validate();
            return exactJournal.Terminal&&exactJournal.TransactionId==TransactionId&&exactJournal.Target==TransactionTarget&&
                exactJournal.Baseline==enrolledReceiptBaseline&&exactJournal.ReviewNotesSha256==ReviewedNotesSha256&&exactJournal.Revision==TerminalJournalRevision&&exactJournal.StartupIdentity==Current&&
                (Phase==PortableStartupPhase.Completed)==(exactJournal.Phase==PortableApplyPhase.Completed);
        }
        catch(Exception){return false;}
    }
}

public static class PortableStartupAnchorCodec
{
    public const int MaxBytes=16*1024;
    private static readonly JsonSerializerOptions Options=new(){MaxDepth=5,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow};
    public static byte[] Encode(PortableStartupAnchor anchor)
    {
        anchor.Validate();byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(anchor,Options);
        if(bytes.Length>MaxBytes)throw new InvalidDataException("Portable startup anchor bounds invalid.");return bytes;
    }
    public static PortableStartupAnchor Decode(ReadOnlySpan<byte> bytes)
    {
        if(bytes.Length is <1 or >MaxBytes)throw new InvalidDataException("Portable startup anchor bounds invalid.");
        try
        {
            var anchor=JsonSerializer.Deserialize<PortableStartupAnchor>(bytes,Options)??throw new InvalidDataException("Portable startup anchor missing.");
            if(!bytes.SequenceEqual(Encode(anchor)))throw new InvalidDataException("Noncanonical portable startup anchor.");return anchor;
        }
        catch(Exception ex)when(ex is JsonException or ArgumentException or FormatException or OverflowException or NullReferenceException)
        {throw new InvalidDataException("Invalid portable startup anchor.",ex);}
    }
}
