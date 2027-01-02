// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using SquadDock.Core.Updates;
using Xunit;

namespace SquadDock.Core.Tests.Updates;
public sealed class PortableDirectoryTransactionTests
{
    private static PortablePayloadProof Proof(string version,long id,char hash)=>new(
        new(version,"v"+version+"-beta."+id,id,id*10,$"Squadock-{version}-Windows-x64-UNSIGNED-BETA.zip",100,new string(hash,64),new string(hash,40)),
        new string(hash,64));
    private static readonly PortablePayloadProof Baseline=Proof("2027.1.12.0",6,'a'),Target=Proof("2027.1.13.0",7,'b');

    // Real ordinary temp directory rename + flushed canonical state files.
    // Native ACL/owner/lock/PE and real release/health probes are separate gates;
    // these inert fixtures deliberately execute no application or installer.
    private sealed class Store:IPortableDirectoryApplyStore,IDisposable
    {
        internal readonly string Root=Path.Combine(Path.GetTempPath(),"squadock-portable-tx-fixture-"+Guid.NewGuid().ToString("N"));
        internal bool Idle=true,FailAfterOldRename;
        internal PortableHealthResult Health=PortableHealthResult.Healthy;
        internal readonly PortableApplyJournal Initial=PortableApplyJournal.Prepare(Guid.NewGuid(),Baseline,Target);
        internal int Renames;
        private string Journal=>Path.Combine(Root,"journal.json");
        internal string PathFor(PortableTreeSlot slot)=>Path.Combine(Root,slot.ToString());
        internal Store()
        {
            Directory.CreateDirectory(Root);
            Create(PortableTreeSlot.App,Baseline);Create(PortableTreeSlot.PreparedTarget,Target);
            Write(Initial);
        }
        private void Create(PortableTreeSlot slot,PortablePayloadProof proof)
        {
            Directory.CreateDirectory(PathFor(slot));
            File.WriteAllBytes(Path.Combine(PathFor(slot),"inert-payload.bin"),Convert.FromHexString(proof.InventorySha256));
        }
        private void Write(PortableApplyJournal j)
        {
            string temp=Path.Combine(Root,"journal-next-"+Guid.NewGuid().ToString("N"));
            using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {file.Write(PortableApplyJournalCodec.Encode(j));file.Flush(true);}
            File.Move(temp,Journal,true);
        }
        public PortableApplyJournal ReadJournal()=>PortableApplyJournalCodec.Decode(File.ReadAllBytes(Journal));
        public void CommitJournal(PortableApplyJournal expected,PortableApplyJournal next)
        {
            Assert.Equal(expected,ReadJournal());Write(next);Assert.Equal(next,ReadJournal());
        }
        public bool VerifyIdleMaintenance()=>Idle;
        public bool VerifyTree(PortableTreeSlot slot,PortablePayloadProof exact,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();string path=PathFor(slot);
            return Directory.Exists(path)&&Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).SequenceEqual(["inert-payload.bin"])&&
                File.ReadAllBytes(Path.Combine(path,"inert-payload.bin")).AsSpan().SequenceEqual(Convert.FromHexString(exact.InventorySha256));
        }
        public bool PositivelyAbsent(PortableTreeSlot slot)=>!Directory.EnumerateFileSystemEntries(Root).Contains(PathFor(slot));
        public void RenameExact(PortableTreeSlot source,PortableTreeSlot destination,PortablePayloadProof exact,CancellationToken ct)
        {
            Assert.True(VerifyTree(source,exact,ct));Assert.True(PositivelyAbsent(destination));
            Directory.Move(PathFor(source),PathFor(destination));Renames++;
            if(FailAfterOldRename&&source==PortableTreeSlot.App&&destination==PortableTreeSlot.Previous)throw new IOException("Interrupted after old rename.");
            Assert.True(VerifyTree(destination,exact,ct));
        }
        public Task<PortableHealthResult> VerifyPublishedNormalHealthAsync(PortablePayloadProof exact,CancellationToken ct)
        {Assert.True(VerifyTree(PortableTreeSlot.App,exact,ct));return Task.FromResult(Health);}
        public void Dispose()=>Directory.Delete(Root,true); // only isolated inert test fixture
    }
    [Fact]
    public async Task CompleteDirectorySwitchRetainsExactPrevious()
    {
        using var s=new Store();var result=await new PortableDirectoryTransaction(s).ApplyPreparedAsync(s.Initial,true);
        Assert.Equal(PortableApplyResult.Completed,result);Assert.Equal(2,s.Renames);
        Assert.True(s.VerifyTree(PortableTreeSlot.App,Target,default));Assert.True(s.VerifyTree(PortableTreeSlot.Previous,Baseline,default));
        Assert.True(PortableDirectoryTransaction.MayStart(s.ReadJournal(),Target,false));Assert.False(PortableDirectoryTransaction.MayStart(s.ReadJournal(),Baseline,false));
    }
    [Fact]
    public async Task KnownStoppedFailedHealthRestoresExactPriorWithoutDeletingTarget()
    {
        using var s=new Store{Health=PortableHealthResult.FailedAndStopped};var result=await new PortableDirectoryTransaction(s).ApplyPreparedAsync(s.Initial,true);
        Assert.Equal(PortableApplyResult.RolledBack,result);Assert.Equal(4,s.Renames);
        Assert.True(s.VerifyTree(PortableTreeSlot.App,Baseline,default));Assert.True(s.VerifyTree(PortableTreeSlot.RejectedTarget,Target,default));
        Assert.True(PortableDirectoryTransaction.MayStart(s.ReadJournal(),Baseline,false));Assert.False(PortableDirectoryTransaction.MayStart(s.ReadJournal(),Baseline,true));
    }
    [Fact]
    public async Task UnconfirmedHealthDoesNotRetryOrRollback()
    {
        using var s=new Store{Health=PortableHealthResult.Unconfirmed};var runtime=new PortableDirectoryTransaction(s);
        Assert.Equal(PortableApplyResult.NeedsInspection,await runtime.ApplyPreparedAsync(s.Initial,true));
        Assert.Equal(PortableApplyPhase.TargetPublished,s.ReadJournal().Phase);Assert.Equal(2,s.Renames);
        Assert.False(PortableDirectoryTransaction.MayStart(s.ReadJournal(),Target,false));
        Assert.Equal(PortableApplyResult.Blocked,await runtime.ApplyPreparedAsync(s.Initial,true));Assert.Equal(2,s.Renames);
    }
    [Fact]
    public async Task CrashAfterOldRenameLeavesDurableIntentAndExactPrior()
    {
        using var s=new Store{FailAfterOldRename=true};var result=await new PortableDirectoryTransaction(s).ApplyPreparedAsync(s.Initial,true);
        Assert.Equal(PortableApplyResult.NeedsInspection,result);Assert.Equal(PortableApplyPhase.MoveOldIntent,s.ReadJournal().Phase);
        Assert.True(s.PositivelyAbsent(PortableTreeSlot.App));Assert.True(s.VerifyTree(PortableTreeSlot.Previous,Baseline,default));
        Assert.True(s.VerifyTree(PortableTreeSlot.PreparedTarget,Target,default));Assert.False(PortableDirectoryTransaction.MayStart(s.ReadJournal(),Baseline,false));
    }
    [Fact]
    public async Task ForeignFileOrActiveClientRefusesBeforeMutation()
    {
        using var s=new Store();var runtime=new PortableDirectoryTransaction(s);
        Assert.Equal(PortableApplyResult.Blocked,await runtime.ApplyPreparedAsync(s.Initial,false));
        s.Idle=false;Assert.Equal(PortableApplyResult.Blocked,await runtime.ApplyPreparedAsync(s.Initial,true));
        s.Idle=true;File.WriteAllText(Path.Combine(s.PathFor(PortableTreeSlot.App),"foreign"),"unknown");
        Assert.Equal(PortableApplyResult.Blocked,await runtime.ApplyPreparedAsync(s.Initial,true));Assert.Equal(0,s.Renames);
        Assert.Equal(s.Initial,s.ReadJournal());
    }
    [Fact]
    public async Task InitialPendingAndTerminalStartupAnchorRequireExactClosureAndJournalPresence()
    {
        using var s=new Store();var initial=PortableStartupAnchor.Enroll(Guid.NewGuid(),Baseline);
        Assert.True(initial.MayStart(Baseline,null,true,Baseline,false));
        Assert.False(initial.MayStart(Baseline,null,false,Baseline,false));
        Assert.False(initial.MayStart(Baseline,s.Initial,false,Baseline,false));
        var pending=initial.Prepare(s.Initial);
        Assert.False(pending.MayStart(Baseline,null,true,Baseline,false));
        Assert.False(pending.MayStart(Baseline,s.Initial,false,Baseline,false));
        Assert.Equal(PortableApplyResult.Completed,await new PortableDirectoryTransaction(s).ApplyPreparedAsync(s.Initial,true));
        var terminal=pending.Complete(s.ReadJournal());
        Assert.True(terminal.MayStart(Baseline,s.ReadJournal(),false,Target,false));
        Assert.False(terminal.MayStart(Baseline,null,true,Target,false));
        Assert.False(terminal.MayStart(Baseline,s.Initial,false,Target,false));
        Assert.Equal(terminal,PortableStartupAnchorCodec.Decode(PortableStartupAnchorCodec.Encode(terminal)));
        Assert.Throws<InvalidDataException>(()=>PortableStartupAnchorCodec.Decode(PortableStartupAnchorCodec.Encode(terminal)[..^1]));
    }
    [Fact]
    public void CanonicalJournalRejectsChangedOrTornBytes()
    {
        var j=PortableApplyJournal.Prepare(Guid.NewGuid(),Baseline,Target);byte[] b=PortableApplyJournalCodec.Encode(j);
        Assert.Equal(j,PortableApplyJournalCodec.Decode(b));
        Assert.Throws<InvalidDataException>(()=>PortableApplyJournalCodec.Decode(b.Append((byte)' ').ToArray()));
        Assert.Throws<InvalidDataException>(()=>PortableApplyJournalCodec.Decode(b[..^4]));
        Assert.Throws<InvalidDataException>(()=>PortableApplyJournal.Prepare(Guid.NewGuid(),Target,Baseline));
    }
    [Fact]
    public void ReviewedReleaseNotesAreDurableAndBoundToPendingAndTerminalAnchor()
    {
        string notes="Reviewed change: \u03b1\u03b2\u03b3\nSecond line\twith tab";
        var journal=PortableApplyJournal.Prepare(Guid.NewGuid(),Baseline,Target,notes);
        var decoded=PortableApplyJournalCodec.Decode(PortableApplyJournalCodec.Encode(journal));
        Assert.Equal(notes,decoded.ReviewedReleaseNotes);
        var enrolled=PortableStartupAnchor.Enroll(Guid.NewGuid(),Baseline);
        var pending=enrolled.Prepare(decoded);
        Assert.True(pending.MatchesPending(decoded));
        Assert.False(pending.MatchesPending(decoded with{ReviewedReleaseNotes=""}));
        Assert.Equal(pending,PortableStartupAnchorCodec.Decode(PortableStartupAnchorCodec.Encode(pending)));
        var terminal=decoded with{Phase=PortableApplyPhase.Completed,Revision=8};
        var completed=pending.Complete(terminal);
        Assert.True(completed.MayStart(Baseline,terminal,false,Target,false));
        Assert.False(completed.MayStart(Baseline,terminal with{ReviewedReleaseNotes="Other notes"},false,Target,false));
        Assert.Throws<InvalidOperationException>(()=>pending.Complete(terminal with{ReviewedReleaseNotes="Other notes"}));
    }
    [Fact]
    public void ReviewedNotesBoundAndCanonicalPlainTextAreEnforced()
    {
        string longest=new string('\u03b1',4096);
        var journal=PortableApplyJournal.Prepare(Guid.NewGuid(),Baseline,Target,longest);
        Assert.Equal(journal,PortableApplyJournalCodec.Decode(PortableApplyJournalCodec.Encode(journal)));
        foreach(string invalid in new[]{longest+"x","a\rb","hidden\u202e","c\u0000d","\ud800"})
            Assert.Throws<InvalidDataException>(()=>PortableApplyJournal.Prepare(Guid.NewGuid(),Baseline,Target,invalid));
    }

}
