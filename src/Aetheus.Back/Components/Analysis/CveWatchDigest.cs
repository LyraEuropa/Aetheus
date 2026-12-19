// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Notifications;
using Aetheus.Shared.Components.Notifications;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// The daily mail of the vulnerability watch (recette R-25, R-26): ONE <c>analysis.cve.detected</c> event for all the
/// projects. User decision 2026-12-14: a grave vulnerability (exploited, Critical or High) leaves at once
/// (<see cref="CveWatchAnnouncement"/>); a less grave one (Medium, Low) leaves only here, at 07:00 Europe/Paris. So this
/// mail lists the matches no mail has told yet (the less grave ones, and a grave one whose immediate mail failed), and
/// the grave ones the immediate mail told since the previous daily mail, marked as already sent. Nothing new and nothing
/// sent since, no mail: what is still open is said by the daily recap, not repeated here, so the user is not flooded
/// (user decision of 2026-11-03). The recipient reads the projects they follow, so the mail
/// of one person never names a project they cannot read. Matches told for the first time are claimed
/// (<c>NotifiedAt</c>) before the event leaves and given back if sending fails, so a failed night is made up by
/// the next one.
/// </summary>
internal sealed class CveWatchDigest(
    CveWatchAnnouncementRepository repository,
    CveWatchHostAnnouncementRepository hostRepository,
    INotificationService notifications,
    ILogger<CveWatchDigest> logger)
{
    private const int ProjectChunk = 100;

    /// <summary>Sends the digest; returns how many matches and host findings it listed (0: nothing to say, nothing sent).
    /// <paramref name="since"/> is when the previous daily mail left: the grave matches and host findings told from then on
    /// are listed as already sent. <paramref name="at"/> is the instant of this daily mail, the one its schedule records as
    /// the next mail's <paramref name="since"/>: what this mail tells for the first time is claimed at that very instant, so
    /// the next mail, which recalls only what was told strictly after it, never recalls it (a clock read here again would be
    /// later and the next mail would list it as already sent). R-41: the CVE of the servers' host systems are told with the
    /// projects their server belongs to, by the same rule (<see cref="VulnerabilityGravity"/>).</summary>
    public async Task<int> SendAsync(DateTime since, DateTime at, CancellationToken ct)
    {
        var listed = await ReadDigestAsync(since, ct).ConfigureAwait(false);
        var fresh = listed.FindAll(match => match.IsNew);
        // A continuation already told is not recalled: the match it carries on was.
        var alreadySent = listed.FindAll(match => match.AlreadySent && !match.Continues);
        // The servers' host findings follow the same rule: the new ones, and the grave ones told at once since `since`.
        var host = await hostRepository.GetDigestAsync(since, ct).ConfigureAwait(false);
        var freshHost = host.FindAll(finding => finding.IsNew);
        var alreadySentHost = host.FindAll(finding => finding.AlreadySent);
        if (fresh.Count == 0 && freshHost.Count == 0 && alreadySent.Count == 0 && alreadySentHost.Count == 0) return 0;
        var claimed = fresh.Count == 0
            ? []
            : await repository.ClaimAsync([.. fresh.Select(match => match.MatchId)], at, ct).ConfigureAwait(false);
        var claimedHost = await ClaimHostAsync(freshHost, claimed, at, ct).ConfigureAwait(false);

        // A continuation (the package moved to another affected version) is marked as told and not listed again.
        var told = fresh.FindAll(match => claimed.Contains(match.MatchId) && !match.Continues);
        if (told.Count == 0 && claimedHost.Count == 0 && alreadySent.Count == 0 && alreadySentHost.Count == 0) return 0;
        told.AddRange(alreadySent);
        var toldHost = freshHost.FindAll(finding => claimedHost.Contains(finding.FindingId));
        toldHost.AddRange(alreadySentHost);
        try
        {
            await notifications.SendEventAsync(
                NotificationEventTypes.CveDetected, CveWatchAnnouncementPayload.Build(told, toldHost, digest: true), ct).ConfigureAwait(false);
        }
        catch
        {
            // Not sent: the new ones are new again tomorrow night. Cancellation takes this path too.
            if (claimed.Count > 0) await repository.ReleaseAsync(claimed, at, CancellationToken.None).ConfigureAwait(false);
            if (claimedHost.Count > 0) await hostRepository.ReleaseAsync(claimedHost, at, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        logger.LogInformation(
            "CVE watch digest: {New} new matches, {AlreadySent} grave matches already sent at once, {Host} new host findings and {HostAlreadySent} grave host findings already sent told",
            told.Count - alreadySent.Count, alreadySent.Count, claimedHost.Count, alreadySentHost.Count);
        return told.Count + toldHost.Count;
    }

    /// <summary>Claims the new host findings; when that fails, the matches already claimed are given back.</summary>
    private async Task<List<long>> ClaimHostAsync(
        List<CveWatchAnnouncedHostFinding> freshHost, List<long> claimed, DateTime now, CancellationToken ct)
    {
        if (freshHost.Count == 0) return [];
        try
        {
            return await hostRepository.ClaimAsync([.. freshHost.Select(finding => finding.FindingId).Distinct()], now, ct).ConfigureAwait(false);
        }
        catch
        {
            if (claimed.Count > 0) await repository.ReleaseAsync(claimed, now, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<List<CveWatchAnnouncedMatch>> ReadDigestAsync(DateTime since, CancellationToken ct)
    {
        var open = new List<CveWatchAnnouncedMatch>();
        var afterProjectId = 0;
        while (await repository.GetDigestProjectIdsAsync(since, afterProjectId, ProjectChunk, ct).ConfigureAwait(false) is { Count: > 0 } projects)
        {
            foreach (var projectId in projects)
                open.AddRange(await repository.GetDigestAsync(projectId, since, ct).ConfigureAwait(false));
            afterProjectId = projects[^1];
        }

        return open;
    }
}
