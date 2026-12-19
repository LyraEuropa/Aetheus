// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.DailyRecap;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// Decides once a day whether the daily CVE mail (<see cref="CveWatchDigest"/>) is due (recette R-25). It leaves at the
/// daily recap's own hour and time zone (07:00 Europe/Paris unless an administrator changed the recap settings), never
/// at another hour (R14-1, user decision 2026-12-14; it used to leave five minutes after the recap): the recap says what is
/// still open, this mail says what is new, so the platform has one hour to set for its daily mails. The recap being
/// switched off does not stop it: a person turns this mail off with their notification preference for
/// <c>analysis.cve.detected</c>. The day is claimed before the send, so a restart, a second instance or a failure never
/// sends a day twice; only the send window (<see cref="DailyRecapClock.SendWindow"/>) after the hour is open to a backend
/// that restarts at that moment, a later restart skips the day.
/// </summary>
internal sealed class CveWatchDigestSchedule(
    IDailyRecapRepository settingsRepository,
    CveWatchDigest digest,
    TimeProvider timeProvider,
    ILogger<CveWatchDigestSchedule> logger)
{
    public async Task<DailyRecapScheduleOutcome> RunScheduledAsync(CancellationToken ct)
    {
        var rows = await settingsRepository.GetSettingRowsAsync(ct).ConfigureAwait(false);
        var settings = DailyRecapSettings.Parse(rows);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (!DailyRecapClock.TryResolveTimeZone(settings.TimeZoneId, out var timeZone))
        {
            logger.LogWarning("[CveWatchDigest] timezone {TimeZone} is unknown on this host; UTC is used", settings.TimeZoneId);
            timeZone = TimeZoneInfo.Utc;
        }

        var decision = DailyRecapClock.Decide(now, enabled: true, settings.SendTime, timeZone, LastSentDate(rows));
        if (decision.Outcome != DailyRecapScheduleOutcome.Due) return decision.Outcome;

        // The grave matches the immediate mail told since the previous daily mail are listed again, as already sent;
        // with no previous daily mail recorded, the last day.
        var since = LastSentAt(rows) ?? now.AddDays(-1);

        // The day is claimed before anything is sent: whatever happens next, it is not sent twice.
        await settingsRepository.SaveSettingRowsAsync(new Dictionary<string, string>
        {
            [DailyRecapSettingKeys.CveDigestLastSentDate] = decision.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            [DailyRecapSettingKeys.CveDigestLastSentAt] = now.ToString("O", CultureInfo.InvariantCulture)
        }, now, ct).ConfigureAwait(false);
        try
        {
            // One instant for the whole mail: the one recorded above, at which it claims what it tells first.
            await digest.SendAsync(since, now, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The day is claimed and will not be retried; the matches told for the first time are given back.
            logger.LogError(exception, "[CveWatchDigest] the nightly CVE mail of {Day} could not be sent", decision.Today);
        }

        return decision.Outcome;
    }

    private static DateOnly? LastSentDate(IReadOnlyDictionary<string, string> rows) =>
        rows.TryGetValue(DailyRecapSettingKeys.CveDigestLastSentDate, out var text)
        && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static DateTime? LastSentAt(IReadOnlyDictionary<string, string> rows) =>
        rows.TryGetValue(DailyRecapSettingKeys.CveDigestLastSentAt, out var text)
        && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at : null;
}
