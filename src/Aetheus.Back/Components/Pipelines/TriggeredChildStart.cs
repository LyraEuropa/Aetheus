// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// D21-27: how far the run a trigger step waits for has got, with the runs it triggered itself.
/// <c>FirstStepHandedAt</c> is when an agent was first handed a step of its own stages (the workspace preparation does not
/// count: it may slip between two stages of another run and the child then wait again). When there is none,
/// <c>AwaitedAPlaceUntil</c> is the last instant an agent polled for its queued work: until then it waited for a place, since
/// then for a machine. Null when no agent ever polled for it. <c>WaitedSinceFirstStep</c> is the time its queued steps waited
/// for a server busy with something else after that first step (<see cref="TriggeredChildWait"/>).
/// </summary>
public sealed record TriggeredChildStart(
    DateTime? FirstStepHandedAt, DateTime? AwaitedAPlaceUntil, TimeSpan WaitedSinceFirstStep = default)
{
    /// <summary>The instant from which the trigger step's timeouts count: the first step handed to the child, moved forward by
    /// what it waited since, else the end of its wait for a place. At most <paramref name="longestWait"/> of that wait is left
    /// out, so a child that never gets a place still ends its step.</summary>
    internal static DateTime CountFrom(TriggeredChildStart? child, DateTime waitStartedAt, DateTime now, TimeSpan longestWait)
    {
        var latest = waitStartedAt + longestWait;
        if (latest > now) latest = now;
        var from = child?.FirstStepHandedAt ?? child?.AwaitedAPlaceUntil ?? waitStartedAt;
        if (from < waitStartedAt) from = waitStartedAt;
        from += child?.WaitedSinceFirstStep ?? TimeSpan.Zero;
        return from > latest ? latest : from;
    }
}
