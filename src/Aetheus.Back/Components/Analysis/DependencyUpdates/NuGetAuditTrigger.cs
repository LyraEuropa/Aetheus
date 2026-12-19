// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Analysis.DependencyBump;
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.DependencyUpdates;
using Aetheus.Shared.Components.VulnerabilityWatch;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>
/// O-23: the packages this process already acted on for a NuGet audit warning, so a CI and a QA run that both report the same package and
/// version start one feed pass or send one notice, not one each. A package left waiting for a pass may be acted on again after
/// <see cref="RetryAfter"/> (the advisory may reach the feed later the same day); one the update flow owns, or one notified by hand, is not
/// acted on again while this memory holds it. The memory holds at most about <see cref="Capacity"/> packages: when it is full, the entries
/// whose wait is over go first, then the oldest ones, settled or not (such a package may be acted on once more if a run reports it again).
/// Held in memory: a restart forgets it, so at most one repeat follows a restart.
/// It also spaces the feed passes the warnings request: whatever project or run reports them, at most one per <see cref="PassInterval"/>,
/// since any commit can write such a line in its log and a feed pass is a global one. A package reported while that interval runs waits here
/// and goes with the next pass requested (<see cref="TryStartPass"/>), never dropped.
/// </summary>
internal sealed class NuGetAuditTriggerMemory(TimeProvider timeProvider)
{
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(6);
    public static readonly TimeSpan PassInterval = TimeSpan.FromHours(1);
    internal const int Capacity = 10_000;
    private const int EvictTo = Capacity * 9 / 10;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _keys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deferred = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPass = DateTimeOffset.MinValue;
    private long _order;

    /// <summary>True when <paramref name="key"/> was not acted on, or its wait is over; it is then held until <see cref="Settle"/> or
    /// <see cref="Release"/>.</summary>
    public bool TryClaim(string key)
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            if (_keys.TryGetValue(key, out var entry) && entry.Until > now) return false;
            Hold(key, now + RetryAfter, now);
            return true;
        }
    }

    /// <summary>Not acted on again while this memory holds it (see the class remarks for when a full memory lets it go).</summary>
    public void Settle(string key)
    {
        lock (_gate) Hold(key, DateTimeOffset.MaxValue, timeProvider.GetUtcNow());
    }

    /// <summary>Acted on again at the next run that reports it.</summary>
    public void Release(string key)
    {
        lock (_gate)
        {
            _keys.Remove(key);
            _deferred.Remove(key);
        }
    }

    /// <summary>Whether packages wait for the next feed pass because the last one was requested less than <see cref="PassInterval"/> ago.</summary>
    public bool HasDeferred
    {
        get
        {
            lock (_gate) return _deferred.Count > 0;
        }
    }

    /// <summary>Keeps <paramref name="keys"/> (claimed) for the next feed pass, while the interval since the last one runs.</summary>
    public void Defer(IEnumerable<string> keys)
    {
        lock (_gate) _deferred.UnionWith(keys);
    }

    /// <summary>True when no feed pass was requested for an audit warning in the last <see cref="PassInterval"/>: the pass is counted from
    /// now and <paramref name="deferred"/> holds the packages that waited for it. <see cref="UndoPass"/> gives the slot back when the feed
    /// service did not take the request.</summary>
    public bool TryStartPass(out IReadOnlyList<string> deferred, out DateTimeOffset previous)
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();
            previous = _lastPass;
            if (_lastPass != DateTimeOffset.MinValue && now - _lastPass < PassInterval)
            {
                deferred = [];
                return false;
            }

            _lastPass = now;
            deferred = [.. _deferred];
            _deferred.Clear();
            return true;
        }
    }

    /// <summary>The pass started by <see cref="TryStartPass"/> was not taken: the interval counts from <paramref name="previous"/> again.</summary>
    public void UndoPass(DateTimeOffset previous)
    {
        lock (_gate) _lastPass = previous;
    }

    private void Hold(string key, DateTimeOffset until, DateTimeOffset now)
    {
        if (!_keys.ContainsKey(key) && _keys.Count >= Capacity) MakeRoom(now);
        _keys[key] = new Entry(until, ++_order);
    }

    /// <summary>The entries whose wait is over first; then, if the memory is still too full, the oldest ones down to <see cref="EvictTo"/>,
    /// except the packages that wait for the next pass (they are few: the next pass takes them within <see cref="PassInterval"/>).</summary>
    private void MakeRoom(DateTimeOffset now)
    {
        foreach (var key in _keys.Where(pair => pair.Value.Until <= now && !_deferred.Contains(pair.Key)).Select(pair => pair.Key).ToList())
            _keys.Remove(key);
        if (_keys.Count < Capacity) return;
        var oldest = _keys.Where(pair => !_deferred.Contains(pair.Key)).OrderBy(pair => pair.Value.Order).Select(pair => pair.Key)
            .Take(_keys.Count - EvictTo).ToList();
        foreach (var key in oldest) _keys.Remove(key);
    }

    private readonly record struct Entry(DateTimeOffset Until, long Order);
}

/// <summary>
/// O-23: a NuGet audit warning (<c>NU1901</c> to <c>NU1904</c>) in the log of a project's CI or QA run starts the automatic update of that
/// package the same day instead of waiting for the daily feed pass. Only for a project whose automatic updates are on, and only the runs of
/// its CI and QA pipelines (<see cref="DependencyUpdateRoles"/>). For each package and version the log names:
/// <list type="bullet">
/// <item>an open match of the project already exists: the update flow owns it, nothing more;</item>
/// <item>the watch does not hold the advisory yet, or has not matched it: a feed pass is requested now, whose matching runs the update pass
/// (<see cref="DependencyUpdatePass"/>) like the daily one; a request the feed service cannot take (not the leader, watch off, a pass
/// already running) is logged and retried at the next run that reports the package; at most one such pass per
/// <see cref="NuGetAuditTriggerMemory.PassInterval"/>, whatever project asks: a package reported meanwhile waits for the next one, which the
/// first run completed after the interval requests (any run of any project: the waiting packages need no new warning);</item>
/// <item>the advisory is matched yet the project has no match: the inventory does not hold the package (a transitive one without
/// <c>packages.lock.json</c>, nor a central pin of <c>Directory.Packages.props</c> with transitive pinning on), so no update can start; the project
/// is told what to add by hand, unless the run is not on the project's integration branch and that branch restores the package only at
/// versions outside the advisory (R14-2: a run of the released version, rebuilt from its sources, reports what the next release no longer
/// has; see <see cref="NuGetAuditIntegrationFix"/>, where every doubt keeps the notice).</item>
/// </list>
/// Nothing here writes to a repository or starts a pipeline: the branch, its CI and QA gates and the merge stay those of the update flow.
/// It never runs on the completion path: <see cref="NuGetAuditTriggerHandler"/> queues it, in its own scope, once the run is completed.
/// </summary>
internal sealed class NuGetAuditTrigger(
    DependencyUpdateRepository repository,
    IVulnerabilitySyncService feeds,
    DependencyUpdateNotices notices,
    NuGetAuditTriggerMemory memory,
    IProjectSourceReader sources,
    TimeProvider timeProvider,
    ILogger<NuGetAuditTrigger> logger)
{
    private const string Ecosystem = "NuGet";
    private const int MaxLines = 500;

    public async Task ProcessAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        var waiting = await ReadWarningsAsync(domainEvent, ct).ConfigureAwait(false);
        if (waiting.Count > 0 || memory.HasDeferred) await RequestPassAsync(waiting, domainEvent.PipelineRunId, ct).ConfigureAwait(false);
    }

    /// <summary>The packages of this run that wait for a feed pass, once the other cases are dealt with; none for a run that is not a CI or
    /// QA run of a project whose updates are on.</summary>
    private async Task<List<string>> ReadWarningsAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct)
    {
        var waiting = new List<string>();
        if (domainEvent.Scope is { ProjectId: null }) return waiting;
        if (await repository.FindAuditRunAsync(domainEvent.PipelineRunId, ct).ConfigureAwait(false) is not { } run) return waiting;
        var pipelines = await repository.GetPipelinesAsync(run.ProjectId, run.SourceRepositoryId ?? 0, ct).ConfigureAwait(false);
        if (DependencyUpdateRoles.Ci(pipelines)?.Id != run.PipelineId && DependencyUpdateRoles.Qa(pipelines)?.Id != run.PipelineId) return waiting;
        var findings = NuGetAuditWarnings.Parse(
            await repository.GetAuditLinesAsync(domainEvent.PipelineRunId, MaxLines, ct).ConfigureAwait(false));

        foreach (var finding in findings)
        {
            var name = VulnerabilityPackageName.Normalize(Ecosystem, finding.PackageName);
            var key = Key(run, name, finding.Version);
            if (!memory.TryClaim(key)) continue;
            if (await repository.HasOpenMatchAsync(run.ProjectId, Ecosystem, name, finding.Version, ct).ConfigureAwait(false))
            {
                memory.Settle(key);
                continue;
            }

            var advisory = finding.Advisory is null
                ? null
                : await repository.FindAuditAdvisoryAsync(finding.Advisory, Ecosystem, name, ct).ConfigureAwait(false);
            if (advisory is { Matched: true })
            {
                var fixedVersion = advisory.FixedVersionFor(Ecosystem, finding.Version);
                if (await IntegrationBranchIsFixedAsync(run, advisory, name, finding.Version, ct).ConfigureAwait(false))
                {
                    // R14-2: a run of another branch than the integration one (the released version, V-1, main): the integration branch
                    // restores the package only at versions outside the advisory. Any doubt notifies below. Nothing is remembered (R14-2
                    // verification): the next run that reports it is judged again, so a version the integration branch brings back is told.
                    logger.LogInformation("NuGet audit in run {RunId} of project {ProjectId}: {Package} {Version} is already fixed on the integration branch; nothing to notify",
                        domainEvent.PipelineRunId, run.ProjectId, finding.PackageName, finding.Version);
                    memory.Release(key);
                    continue;
                }

                await NotifyNotInInventoryAsync(run, finding, fixedVersion, domainEvent.PipelineRunId, ct).ConfigureAwait(false);
                memory.Settle(key);
                continue;
            }

            waiting.Add(key);
        }

        return waiting;
    }

    /// <summary>R14-2: whether the vulnerable version only lives in a run of another branch than the integration one (the released revision,
    /// which the next release replaces), the integration branch restoring the package only outside the advisory: telling the project to fix
    /// it by hand would then be a false alarm. The rules, all fail-safe, are those of <see cref="NuGetAuditIntegrationFix"/>.</summary>
    private async Task<bool> IntegrationBranchIsFixedAsync(
        DependencyUpdateAuditRun run, DependencyUpdateAuditAdvisory advisory, string package, string reported, CancellationToken ct)
    {
        if (NuGetAuditIntegrationFix.IntegrationBranchOffTheRun(run) is not { } integration) return false;
        var inventories = await repository.GetRepositoryInventoriesAsync(run.ProjectId, run.SourceRepositoryId, Ecosystem, package, ct).ConfigureAwait(false);
        if (!NuGetAuditIntegrationFix.Proves(run, advisory, reported, inventories)) return false;
        foreach (var inventory in inventories)
        {
            // R14-2 verification: an inventory read before the last push to the integration branch may miss the version it brought back.
            var head = inventory.RepositoryId is { } repositoryId
                ? await sources.ReadTreeAsync(repositoryId, NuGetAuditIntegrationFix.IntegrationRevision(integration), ct).ConfigureAwait(false)
                : null;
            if (!NuGetAuditIntegrationFix.IsCurrent(inventory, head?.CommitSha)) return false;
        }

        return true;
    }

    /// <summary>The memory key of a reported package and version. A run off the integration branch (the released version) has its own, with
    /// its branch: what it leads to (nothing, when that branch is proved fixed) never holds back the notice of an integration branch run.</summary>
    private static string Key(DependencyUpdateAuditRun run, string package, string version)
    {
        var key = $"{run.ProjectId}|{package}|{version}";
        return NuGetAuditIntegrationFix.IntegrationBranchOffTheRun(run) is null ? key : $"{key}|{run.BranchName?.Trim()}";
    }

    /// <summary>One feed pass for the packages of this run and those that waited for it, unless one was requested less than
    /// <see cref="NuGetAuditTriggerMemory.PassInterval"/> ago: they then wait for the next one.</summary>
    private async Task RequestPassAsync(List<string> waiting, int runId, CancellationToken ct)
    {
        if (!memory.TryStartPass(out var deferred, out var previous))
        {
            memory.Defer(waiting);
            if (waiting.Count > 0)
                logger.LogInformation("NuGet audit in run {RunId}: {Count} vulnerable packages the watch does not hold yet wait for the next feed pass (one per {Interval} at most)",
                    runId, waiting.Count, NuGetAuditTriggerMemory.PassInterval);
            return;
        }

        List<string> keys = [.. deferred, .. waiting];
        var outcome = await feeds.RequestAsync(ct).ConfigureAwait(false);
        if (outcome is VulnerabilityPassRequestOutcome.Requested or VulnerabilityPassRequestOutcome.AlreadyRequested)
        {
            logger.LogInformation("NuGet audit in run {RunId}: {Count} vulnerable packages the watch does not hold yet ({Deferred} of earlier runs); a feed pass was requested",
                runId, keys.Count, deferred.Count);
            return;
        }

        memory.UndoPass(previous);
        foreach (var key in keys) memory.Release(key);
        logger.LogWarning("NuGet audit in run {RunId}: {Count} vulnerable packages wait for a feed pass, which was not requested ({Outcome}); the next run that reports them asks again",
            runId, keys.Count, outcome);
    }

    /// <summary>The package is not in the inventory, so the update flow never sees it: the notice says what to pin by hand.</summary>
    private async Task NotifyNotInInventoryAsync(DependencyUpdateAuditRun run, NuGetAuditFinding finding, string? fixedVersion, int runId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        // Never saved: it only carries the fields of the notice, as a stored update would.
        var update = new DependencyUpdate
        {
            OrganizationId = run.OrganizationId,
            ProjectId = run.ProjectId,
            Ecosystem = Ecosystem,
            PackageName = finding.PackageName,
            FromVersion = finding.Version,
            TargetVersion = fixedVersion ?? string.Empty,
            Advisory = finding.Advisory ?? finding.Code,
            Status = DependencyUpdateStatus.Refused,
            CreatedAt = now,
            UpdatedAt = now
        };
        var detail = $"{finding.Code} in run {runId}: {finding.PackageName} {finding.Version} is vulnerable, but the project inventory does not list it "
                     + "(a package that only comes in through another one is inventoried from packages.lock.json), so Aetheus cannot update it. "
                     + "Turning on RestorePackagesWithLockFile and committing the lock files lets Aetheus pin it on its own next time.";
        var instruction = string.IsNullOrEmpty(fixedVersion)
            ? DependencyUpdateManualFix.For(Ecosystem, finding.PackageName, finding.Version, null, "packages.lock.json", update.Advisory)
            : NuGetTransitivePin.ManualFix(finding.PackageName, fixedVersion);
        await notices.ManualAsync(update, DependencyUpdateManualOutcome.NotInInventory, detail, instruction, ct).ConfigureAwait(false);
        logger.LogInformation("NuGet audit in run {RunId} of project {ProjectId}: {Package} {Version} is not in the inventory; the fix by hand was notified",
            runId, run.ProjectId, finding.PackageName, finding.Version);
    }
}
