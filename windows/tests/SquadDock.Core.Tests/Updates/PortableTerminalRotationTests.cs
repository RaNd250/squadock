// SPDX-License-Identifier: AGPL-3.0-or-later
using SquadDock.Core.Updates;
using Xunit;

namespace SquadDock.Core.Tests.Updates;
public sealed class PortableTerminalRotationTests
{
    private static PortablePayloadProof P(int n)=>new(new($"2027.1.{n}.0",$"v2027.1.{n}.0-beta.{n}",n,n*100,
        $"Squadock-2027.1.{n}.0-Windows-x64-UNSIGNED-BETA.zip",100,new string((char)('a'+n-12),64),new string((char)('a'+n-12),40)),new string((char)('a'+n-12),64));
    private static PortableApplyJournal Terminal(PortableApplyJournal j,bool success)=>j with
        {Revision=success?6:8,Phase=success?PortableApplyPhase.Completed:PortableApplyPhase.RolledBack};
    private static PortableRetainedTree Retained(PortableApplyJournal j)=>j.Phase==PortableApplyPhase.Completed
        ?new("Previous-"+j.TransactionId.ToString("N"),j.Baseline):new("Rejected-"+j.TransactionId.ToString("N"),j.Target);
    [Fact]
    public void RotationRetainsEveryReviewedTreeAndRejectsFailedCandidateReplay()
    {
        var a=P(12);var p=PortableApplyJournal.Prepare(Guid.NewGuid(),a,P(13));var first=Terminal(p,true);
        var anchor=PortableStartupAnchor.Enroll(Guid.NewGuid(),a).Prepare(p).Complete(first);
        var r=PortableTerminalRotation.Begin(anchor,a,first,[Retained(first)],P(13),false);
        var second=PortableApplyJournal.Prepare(Guid.NewGuid(),P(13),P(14));
        Assert.Throws<InvalidOperationException>(()=>r.Prepare(second,[Retained(first)],P(13),false,false));
        Assert.Throws<InvalidDataException>(()=>r.Prepare(second,[],P(13),true,false));
        var pending=r.Prepare(second,[Retained(first)],P(13),true,false);
        Assert.False(pending.MayStart(first,[Retained(first)],P(13),false));
        var failed=Terminal(second,false);
        var next=pending.Complete(failed,[Retained(first),Retained(failed)],P(13));
        Assert.True(next.MayStart(failed,[Retained(first),Retained(failed)],P(13),false));
        Assert.False(next.MayStart(failed,[Retained(failed)],P(13),false));
        Assert.Throws<InvalidDataException>(()=>next.Prepare(PortableApplyJournal.Prepare(Guid.NewGuid(),P(13),P(14)),
            [Retained(first),Retained(failed)],P(13),true,false));
        var third=PortableApplyJournal.Prepare(Guid.NewGuid(),P(13),P(15));var final=Terminal(third,true);
        next=next.Prepare(third,[Retained(first),Retained(failed)],P(13),true,false).Complete(final,[Retained(first),Retained(failed),Retained(final)],P(15));
        Assert.True(next.MayStart(final,[Retained(first),Retained(failed),Retained(final)],P(15),false));
        Assert.Throws<InvalidOperationException>(()=>next.Prepare(PortableApplyJournal.Prepare(Guid.NewGuid(),P(15),P(16)),
            [Retained(first),Retained(failed),Retained(final)],P(15),true,false));
    }
}
