// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Shared;

/// <summary>The sentences that go with an online counter that is not a measured number (R-23): « no audience
/// event for more than 24 hours » when the collection delivered before and went silent past its horizon, « no
/// data ever received » when it never delivered. The counter itself shows a plain 0 in those states (user
/// request 2026-12-17); these sentences stay as a tooltip or detail so the information is not lost.</summary>
public static class OnlineAudienceText
{
    /// <summary>The sentence that explains why the shown zero is not a measured one, null when the count is
    /// measured or there is no counter.</summary>
    public static string? UnmeasuredHint(IStringLocalizer localizer, OnlineAudienceState state, DateTime? lastEventAtUtc)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return state switch
        {
            OnlineAudienceState.Waiting => WaitingHint(localizer, lastEventAtUtc),
            OnlineAudienceState.NoDataReceived => localizer["OnlineUsersNoDataHint"].Value,
            _ => null
        };
    }

    /// <summary>« Aucun événement d'audience depuis plus de 24 heures ... » followed by the last data
    /// received (local time) or by the statement that nothing was ever received.</summary>
    public static string WaitingHint(IStringLocalizer localizer, DateTime? lastEventAtUtc)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        var since = LastEventText(localizer, lastEventAtUtc) ?? localizer["OnlineUsersWaitingNever"].Value;
        return $"{localizer["OnlineUsersWaitingHint"].Value} {since}";
    }

    /// <summary>« Dernière donnée reçue le ... » in local time, null when nothing was ever received.</summary>
    public static string? LastEventText(IStringLocalizer localizer, DateTime? lastEventAtUtc)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        return lastEventAtUtc is { } at
            ? localizer["OnlineUsersWaitingLast", DateTime.SpecifyKind(at, DateTimeKind.Utc).ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)].Value
            : null;
    }
}
