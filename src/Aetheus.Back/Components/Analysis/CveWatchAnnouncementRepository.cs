// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Components.Analysis;

/// <summary>One affected package of a project that the watch announces. <see cref="IsNew"/> is true while no mail has told it;
/// <see cref="AlreadySent"/> is true in the daily mail for a grave one the immediate mail already told since the last daily mail.
/// <see cref="Continues"/> is true for a new match that only carries on one a mail already told and that was still open when this one
/// last opened (the package moved to another affected version): it is marked as told, never told again.</summary>
internal sealed record CveWatchAnnouncedMatch(
    long MatchId,
    int OrganizationId,
    int ProjectId,
    string ProjectName,
    string RuleId,
    string PackageName,
    string Version,
    string? FixedVersion,
    AnalysisSeverity Severity,
    bool Exploited,
    bool IsNew,
    bool AlreadySent = false,
    bool Continues = false);

/// <summary>
/// What the watch mails about: the open matches that are certain (affected, not "to verify") and whose finding is
/// open (a risk someone accepted, or marked a false positive, is not news), split by how grave their advisory is
/// (user decision 2026-12-14: grave ones leave at once, the others only in the daily mail of 07:00 Europe/Paris).
/// <para>How grave a match is follows <see cref="VulnerabilityGravity"/>, the rule the host findings of the servers share.</para>
/// <para><c>NotifiedAt</c> is what makes a match new: set by whichever mail tells it first (the immediate mail for a
/// grave one, the daily mail for a less grave one or for a grave one whose immediate mail failed), persisted, so a
/// match is told once per project however many scans or restarts follow, and cleared when the match comes back after a
/// fix.</para>
/// </summary>
internal sealed class CveWatchAnnouncementRepository(AppDbContext db)
{
    private IQueryable<VulnerabilityMatch> Open() =>
        db.VulnerabilityMatches.Where(match => match.ClosedAt == null
            && match.Status == VulnerabilityMatchStatus.Affected
            && match.AnalysisFinding != null
            && match.AnalysisFinding.Status == AnalysisFindingStatus.Open);

    /// <summary>The grave matches (<see cref="VulnerabilityGravity.Grave"/>): exploited, Critical or High (published by its
    /// own advisory or by another advisory of the same CVE).</summary>
    private IQueryable<VulnerabilityMatch> Grave() =>
        Open().Where(VulnerabilityGravity.Of<VulnerabilityMatch>(match => match.Advisory, VulnerabilityGravity.Grave(db.VulnerabilityAdvisories)));

    /// <summary>The less grave matches (<see cref="VulnerabilityGravity.LessGrave"/>): Medium or Low as the source published it, not exploited.</summary>
    private IQueryable<VulnerabilityMatch> LessGrave() =>
        Open().Where(VulnerabilityGravity.Of<VulnerabilityMatch>(match => match.Advisory, VulnerabilityGravity.LessGrave));

    /// <summary>Every NEW grave match, of every project: what the immediate mail of a pass tells.</summary>
    public async Task<List<CveWatchAnnouncedMatch>> GetNewSevereAsync(CancellationToken ct) =>
        await Project(Grave().AsNoTracking().Where(match => match.NotifiedAt == null)).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>The grave matches the daily mail lists: not told yet (their immediate mail failed), or told after
    /// <paramref name="since"/> (by the immediate mail since the last daily mail), the latter marked as already sent. Strictly
    /// after: the last daily mail claims what it tells at the very instant it records as <paramref name="since"/>, and what it
    /// told itself is not to be recalled.</summary>
    private IQueryable<VulnerabilityMatch> GraveForDigest(DateTime since) =>
        Grave().Where(match => match.NotifiedAt == null || match.NotifiedAt > since);

    /// <summary>The less grave matches the daily mail lists: those no mail has told yet.</summary>
    private IQueryable<VulnerabilityMatch> LessGraveForDigest() =>
        LessGrave().Where(match => match.NotifiedAt == null);

    /// <summary>The projects, after <paramref name="afterProjectId"/>, that the daily mail has something to say about.</summary>
    public async Task<List<int>> GetDigestProjectIdsAsync(DateTime since, int afterProjectId, int take, CancellationToken ct) =>
        await GraveForDigest(since).Select(match => match.ProjectId)
            .Union(LessGraveForDigest().Select(match => match.ProjectId))
            .Where(projectId => projectId > afterProjectId)
            .OrderBy(projectId => projectId)
            .Take(take)
            .ToListAsync(ct).ConfigureAwait(false);

    /// <summary>What the daily mail lists for one project: the new matches, grave or less grave, and the grave ones already
    /// sent since <paramref name="since"/>.</summary>
    public async Task<List<CveWatchAnnouncedMatch>> GetDigestAsync(int projectId, DateTime since, CancellationToken ct)
    {
        var grave = await Project(GraveForDigest(since).AsNoTracking().Where(match => match.ProjectId == projectId)).ToListAsync(ct).ConfigureAwait(false);
        var lessGrave = await Project(LessGraveForDigest().AsNoTracking().Where(match => match.ProjectId == projectId)).ToListAsync(ct).ConfigureAwait(false);
        return [.. grave, .. lessGrave];
    }

    /// <summary>A vulnerability is told once per project: a match of the same advisory and package in the same project that a mail
    /// already told and that was still open when this one last opened (a version move that stays affected closes the old match
    /// and opens another in the same pass) makes this one a continuation. One closed before this one last opened was fixed: the
    /// vulnerability came back, and that is news again. "Last opened" is <c>ReopenedAt ?? FirstMatchedAt</c>: a match that
    /// reopens after a fix keeps its first instant, and comparing with it would take the fix of another match for a move.</summary>
    private IQueryable<CveWatchAnnouncedMatch> Project(IQueryable<VulnerabilityMatch> matches) =>
        matches.OrderBy(match => match.Id)
            .Select(match => new CveWatchAnnouncedMatch(
                match.Id, match.OrganizationId, match.ProjectId, match.Project.Name, match.Advisory.PrimaryCveId ?? match.Advisory.ExternalId,
                match.PackageName, match.Version, match.FixedVersion, match.Advisory.Severity, match.Advisory.KevAddedAt != null,
                match.NotifiedAt == null, match.NotifiedAt != null,
                db.VulnerabilityMatches.Any(other => other.Id != match.Id
                    && other.ProjectId == match.ProjectId
                    && other.AdvisoryId == match.AdvisoryId
                    && other.Ecosystem == match.Ecosystem
                    && other.PackageName == match.PackageName
                    && other.NotifiedAt != null
                    && (other.ClosedAt == null || other.ClosedAt >= (match.ReopenedAt ?? match.FirstMatchedAt)))));

    /// <summary>
    /// Marks these matches as announced and returns the ones this call marked. A match another pass marked
    /// meanwhile is not returned, so two passes at once announce it once.
    /// </summary>
    public async Task<List<long>> ClaimAsync(IReadOnlyCollection<long> matchIds, DateTime at, CancellationToken ct)
    {
        var ids = matchIds.ToList();
        var now = ToStoredPrecision(at);
        if (await SetNotifiedAtAsync(ids, expected: null, value: now, ct).ConfigureAwait(false) == 0) return [];
        return await db.VulnerabilityMatches.AsNoTracking()
            .Where(match => ids.Contains(match.Id) && match.NotifiedAt == now)
            .Select(match => match.Id)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Takes back a claim whose announcement failed, so the next pass makes it again.</summary>
    public async Task ReleaseAsync(IReadOnlyCollection<long> matchIds, DateTime claimedAt, CancellationToken ct) =>
        await SetNotifiedAtAsync([.. matchIds], expected: ToStoredPrecision(claimedAt), value: null, ct).ConfigureAwait(false);

    /// <summary>One statement: the rows still holding <paramref name="expected"/> take <paramref name="value"/>, so a
    /// row another pass changed meanwhile is left alone. Returns how many it changed.</summary>
    private async Task<int> SetNotifiedAtAsync(List<long> ids, DateTime? expected, DateTime? value, CancellationToken ct)
    {
        var rows = db.VulnerabilityMatches.Where(match => ids.Contains(match.Id) && match.NotifiedAt == expected);
        if (db.Database.IsRelational())
            return await rows.ExecuteUpdateAsync(update => update.SetProperty(match => match.NotifiedAt, value), ct).ConfigureAwait(false);

        // The in-memory provider has no bulk update: same change, row by row.
        var tracked = await rows.ToListAsync(ct).ConfigureAwait(false);
        foreach (var match in tracked) match.NotifiedAt = value;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        foreach (var match in tracked) db.Entry(match).State = EntityState.Detached;
        return tracked.Count;
    }

    /// <summary>PostgreSQL keeps microseconds: the claim is found again by the value it was stored with.</summary>
    private static DateTime ToStoredPrecision(DateTime value) =>
        new(value.Ticks - value.Ticks % (TimeSpan.TicksPerMillisecond / 1000), DateTimeKind.Utc);
}
