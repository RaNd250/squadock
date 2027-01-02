// SPDX-License-Identifier: AGPL-3.0-or-later
using SquadDock.Core.Updates;
using SquadDock.Core.ViewModels;
using Xunit;

namespace SquadDock.Core.Tests.Updates;

public sealed class InteractiveUpdateIdlePolicyTests
{
    private static readonly InteractiveUpdateIdleObservation Idle=new(true,true,true,true,true,true,true,true,true,true,true,false,TimeSpan.FromSeconds(1));
    [Fact]
    public void EveryUnknownBusyChangedOrStaleObservationBlocks()
    {
        Assert.True(InteractiveUpdateIdlePolicy.IsIdle(Idle));
        foreach(var bad in new[]{Idle with{WindowVisible=false},Idle with{AccountKnown=false},Idle with{PartyKnown=false},
            Idle with{AccountPartyAgree=false},Idle with{ExplicitPartyIdle=false},Idle with{AudioKnown=false},Idle with{AudioIdle=false},
            Idle with{UserOperationIdle=false},Idle with{DialogsIdle=false},Idle with{DraftEmpty=false},Idle with{SessionUnchanged=false},
            Idle with{CancellationRequested=true},Idle with{SinceConfirmedBridgePoll=TimeSpan.FromSeconds(6)},Idle with{SinceConfirmedBridgePoll=TimeSpan.FromSeconds(-1)}})
            Assert.False(InteractiveUpdateIdlePolicy.IsIdle(bad));
    }
    [Fact]
    public void ParsedBridgeFactsCannotBeInferredFromEmptyOrFailedState()
    {
        var account=new AccountViewModel(null);var party=new PartyViewModel(null);
        Assert.False(account.StatusKnown);Assert.False(party.UpdateIdleKnown);
        account.ApplyStatusJson("{\"signed_in\":false,\"party\":null}");
        party.ApplyStatusJson("{\"signed_in\":false,\"party\":null}");
        Assert.True(account.StatusKnown);Assert.True(party.UpdateIdleKnown);
        account.ApplyStatusJson("{}");party.ApplyStatusJson("{}");
        Assert.False(account.StatusKnown);Assert.False(party.UpdateIdleKnown);
        party.ApplyStatusJson("{\"signed_in\":true,\"party\":{\"stage\":\"failed\"}}");
        Assert.False(party.UpdateIdleKnown);
        party.ApplyStatusJson("{\"signed_in\":false,\"party\":{\"stage\":\"live\"}}");
        Assert.False(party.UpdateIdleKnown);
    }
    [Fact]
    public void FinalExitNeedsSecondApprovalExactHandoffAndAllPendingReadsStopped()
    {
        Assert.True(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle,true,true,true));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle,false,true,true));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle,true,false,true));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle,true,true,false));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle with{SessionUnchanged=false},true,true,true));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle with{AudioIdle=false},true,true,true));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle with{DraftEmpty=false},true,true,true));
        Assert.False(InteractiveUpdateIdlePolicy.MayVoluntarilyExit(Idle with{CancellationRequested=true},true,true,true));
        Assert.True(InteractiveUpdateIdlePolicy.HoldUnrelatedCloseAfterAmbiguousHandoff(TimeSpan.FromSeconds(45)));
        Assert.True(InteractiveUpdateIdlePolicy.HoldUnrelatedCloseAfterAmbiguousHandoff(TimeSpan.FromSeconds(-1)));
        Assert.False(InteractiveUpdateIdlePolicy.HoldUnrelatedCloseAfterAmbiguousHandoff(TimeSpan.FromSeconds(50)));
    }
}
