// SPDX-License-Identifier: AGPL-3.0-or-later
namespace SquadDock.Core.Updates;

/// <summary>Local client readiness only. Does not confer filesystem/launch
/// privilege or independently verified package/apply capability.</summary>
public sealed record InteractiveUpdateIdleObservation(
    bool WindowVisible,bool AccountKnown,bool PartyKnown,bool AccountPartyAgree,bool ExplicitPartyIdle,
    bool AudioKnown,bool AudioIdle,bool UserOperationIdle,bool DialogsIdle,bool DraftEmpty,
    bool SessionUnchanged,bool CancellationRequested,TimeSpan SinceConfirmedBridgePoll);

public static class InteractiveUpdateIdlePolicy
{
    public static bool IsIdle(InteractiveUpdateIdleObservation o)=>o.WindowVisible&&o.AccountKnown&&o.PartyKnown&&
        o.AccountPartyAgree&&o.ExplicitPartyIdle&&o.AudioKnown&&o.AudioIdle&&o.UserOperationIdle&&o.DialogsIdle&&
        o.DraftEmpty&&o.SessionUnchanged&&!o.CancellationRequested&&o.SinceConfirmedBridgePoll>=TimeSpan.Zero&&
        o.SinceConfirmedBridgePoll<=TimeSpan.FromSeconds(5);
}
