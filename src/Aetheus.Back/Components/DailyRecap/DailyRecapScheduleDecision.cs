// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.DailyRecap;

/// <summary>Why the scheduler sends the recap now, or does not.</summary>
internal enum DailyRecapScheduleOutcome
{
    /// <summary>Inside the send window (the send time of today up to <see cref="DailyRecapClock.SendWindow"/> after it) and today
    /// has not been sent: send, once.</summary>
    Due,

    /// <summary>The send window of today is over and nothing was sent in it (the backend was down): nothing is sent late,
    /// the next send is tomorrow at the send time.</summary>
    Missed,

    /// <summary>The recap is switched off.</summary>
    Disabled,

    /// <summary>Today's send time has not come yet.</summary>
    NotYet,

    /// <summary>Today was already sent (or claimed by another instance).</summary>
    AlreadySent
}

/// <summary>The scheduler's verdict: <see cref="Today"/> is the local date the send is claimed under, and
/// <see cref="CoveredDay"/> the previous calendar day the recap tells about.</summary>
internal sealed record DailyRecapScheduleDecision(DailyRecapScheduleOutcome Outcome, DateOnly Today)
{
    public DateOnly CoveredDay => Today.AddDays(-1);
}

