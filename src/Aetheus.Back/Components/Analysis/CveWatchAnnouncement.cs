// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Notifications;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Notifications;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// After each matching pass (and after the publication of its findings, which is registered first), and after each
/// computation of the servers' host findings, tells at once what is both NEW and grave (<see cref="VulnerabilityGravity"/>):
/// exploited in the wild (KEV), Critical or High (recette R-25; user decision 2026-12-14: "si c'est des vulnérabilités
/// graves, il faut que ça parte tout de suite"), for the dependencies of the projects and for the host systems of their
/// servers alike. Everything the pass found goes out in ONE <c>analysis.cve.detected</c> event for all the projects
/// (recette R-26), a server's host findings in its own section; each recipient reads the projects they follow, under their
/// notification preference. A Medium or Low one does not leave here: it waits for the daily mail of 07:00 Europe/Paris
/// (<see cref="CveWatchDigest"/>), which also lists again, as already sent, the grave ones told here since the previous
/// one. A match or host finding is announced once: <c>NotifiedAt</c> is persisted before the event leaves, and cleared again
/// if sending fails, so neither the next scan nor a restart repeats it. One that comes back after a fix is new again (a
/// match has its <c>NotifiedAt</c> cleared by the matching, a host finding is a new row), so it is announced again; one that
/// only carries on one already told (the package moved to another version that is still affected) is marked as told without
/// a mail. Nothing is carried from one pass to the next, so a pass that was missed is made up by the next.
/// </summary>
internal sealed class CveWatchAnnouncement(
    CveWatchAnnouncementRepository repository,
    CveWatchHostAnnouncementRepository hostRepository,
    INotificationService notifications,
    TimeProvider timeProvider,
    ILogger<CveWatchAnnouncement> logger)
    : IDomainEventHandler<VulnerabilityMatchesChangedEvent>, IDomainEventHandler<ServerHostFindingsChangedEvent>
{
    public Task HandleAsync(VulnerabilityMatchesChangedEvent domainEvent, CancellationToken ct = default) => HandleAsync(ct);

    public Task HandleAsync(ServerHostFindingsChangedEvent domainEvent, CancellationToken ct = default) => HandleAsync(ct);

    private async Task HandleAsync(CancellationToken ct)
    {
        try
        {
            var announced = await AnnounceAsync(ct).ConfigureAwait(false);
            if (announced > 0)
                logger.LogInformation("CVE watch announcement: {Count} new grave matches and host findings announced at once", announced);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "CVE watch announcement failed; the new grave matches and host findings stay pending");
        }
    }

    private async Task<int> AnnounceAsync(CancellationToken ct)
    {
        var found = await repository.GetNewSevereAsync(ct).ConfigureAwait(false);
        var foundHost = await hostRepository.GetNewGraveAsync(ct).ConfigureAwait(false);
        if (found.Count == 0 && foundHost.Count == 0) return 0;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var claimed = found.Count == 0
            ? []
            : (await repository.ClaimAsync([.. found.Select(match => match.MatchId)], now, ct).ConfigureAwait(false)).ToHashSet();
        var claimedHost = await ClaimHostAsync(foundHost, claimed, now, ct).ConfigureAwait(false);
        // A continuation (the package moved to another affected version) is marked as told above and never told again.
        var matches = found.FindAll(match => claimed.Contains(match.MatchId) && !match.Continues);
        var hostFindings = foundHost.FindAll(finding => claimedHost.Contains(finding.FindingId));
        if (matches.Count == 0 && hostFindings.Count == 0) return 0;
        try
        {
            await notifications.SendEventAsync(
                NotificationEventTypes.CveDetected, CveWatchAnnouncementPayload.Build(matches, hostFindings, digest: false), ct).ConfigureAwait(false);
        }
        catch
        {
            // Not sent: the next pass finds them again. Cancellation takes this path too.
            if (claimed.Count > 0) await repository.ReleaseAsync([.. claimed], now, CancellationToken.None).ConfigureAwait(false);
            if (claimedHost.Count > 0) await hostRepository.ReleaseAsync([.. claimedHost], now, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return matches.Count + hostFindings.Select(finding => finding.FindingId).Distinct().Count();
    }

    /// <summary>Claims the new grave host findings; when that fails, the matches already claimed are given back.</summary>
    private async Task<HashSet<long>> ClaimHostAsync(
        List<CveWatchAnnouncedHostFinding> foundHost, HashSet<long> claimed, DateTime now, CancellationToken ct)
    {
        if (foundHost.Count == 0) return [];
        try
        {
            return [.. await hostRepository.ClaimAsync([.. foundHost.Select(finding => finding.FindingId).Distinct()], now, ct).ConfigureAwait(false)];
        }
        catch
        {
            if (claimed.Count > 0) await repository.ReleaseAsync([.. claimed], now, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
