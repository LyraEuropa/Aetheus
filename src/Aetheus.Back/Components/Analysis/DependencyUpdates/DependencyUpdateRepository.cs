// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Data.Entities;
using Aetheus.Shared.Components.DependencyUpdates;
using Aetheus.Shared.Components.VulnerabilityWatch;
using Microsoft.EntityFrameworkCore;

namespace Aetheus.Back.Components.Analysis.DependencyUpdates;

/// <summary>One open match an update may answer: its package as the inventory holds it, and where.</summary>
internal sealed record DependencyUpdateCandidate(
    long MatchId, int OrganizationId, int ProjectId, int RepositoryId, string Ecosystem, string PackageName, string Version,
    string SourcePath, string Advisory, string? FixedVersion);

/// <summary>A pipeline of the project that may run on an update's branch.</summary>
internal sealed record DependencyUpdatePipeline(
    int Id, string Name, string? TemplateReferenceName, int? SourceRepositoryId, PipelineTriggerType TriggerType, string YamlDefinition);

/// <summary>A pipeline and its owner, the user an automated run of it is authorized against (F-EXEC-1b).</summary>
internal sealed record DependencyUpdateOwnedPipeline(int Id, string? Owner);

/// <summary>The pull request of an update: its row id, its number in the repository, its state, once merged its merge commit, and the branch
/// it merges into.</summary>
internal sealed record DependencyUpdatePullRequest(int Id, int Number, PullRequestStatus Status, string? MergeCommitSha, string TargetBranch);

/// <summary>A run found for a pipeline on an update's branch and commit.</summary>
internal sealed record DependencyUpdateRunRow(int Id, PipelineStatus Status);

/// <summary>O-23: a completed run of a project whose automatic updates are on, as the NuGet audit trigger reads it: the branch it built
/// (<see cref="PipelineRun.BranchName"/>) and the project's integration branch (<see cref="Project.DefaultBranch"/>, the branch its
/// pipelines read, R-31), either null when not known.</summary>
internal sealed record DependencyUpdateAuditRun(
    int ProjectId, int OrganizationId, string ProjectName, int PipelineId, int? SourceRepositoryId, string? BranchName, string? IntegrationBranch);

/// <summary>O-23: what the watch holds of an advisory NuGet audit named: whether its matching is done (a pass would find nothing more), and
/// the version that fixes the package, when the advisory gives one.</summary>
internal sealed record DependencyUpdateAuditAdvisory(bool Matched, IReadOnlyList<DependencyUpdateAuditPackage> Packages)
{
    /// <summary>
    /// R14-2 review: the fix of the range that holds the reported version. An advisory fixed apart on several release lines (10.0.5 and
    /// 11.0.2) states one fix per line, and <see cref="VulnerabilityAffectedPackage.FixedVersion"/> keeps only the last one. A package row
    /// without ranges states its one fix. Null when no range holds the version, when two fixes could apply, or when the ranges cannot be
    /// read: the fix is then not known, and nothing is concluded from it.
    /// </summary>
    public string? FixedVersionFor(string ecosystem, string version)
    {
        var fixes = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var package in Packages)
        {
            if (package.RangesJson is null) fixes.Add(package.FixedVersion);
            else if (VulnerabilityVersionEvaluator.FixesHolding(ecosystem, version, package.RangesJson) is { } holding) fixes.UnionWith(holding);
            else fixes.Add(null);
        }

        return fixes.Count == 1 ? fixes.Single() : null;
    }

    /// <summary>R14-2: whether a package row of the advisory states <paramref name="version"/> affected, as the watch reads it.</summary>
    public bool Affects(string ecosystem, string version) =>
        Packages.Any(package => VulnerabilityVersionEvaluator.Evaluate(ecosystem, version, package.RangesJson, package.VersionsJson)
            == VulnerabilityMatchStatus.Affected);

    /// <summary>R14-2: whether every package row, read in full, leaves <paramref name="version"/> out. A row that cannot be read, or that
    /// states no range and no version (only a fix), may hold it: false, as for an advisory with no row.</summary>
    public bool Excludes(string ecosystem, string version) =>
        Packages.Count > 0
        && Packages.All(package => VulnerabilityVersionEvaluator.Evaluate(ecosystem, version, package.RangesJson, package.VersionsJson) is null);
}

/// <summary>One affected package row of an advisory: its ranges and affected versions as published, and its last fix.</summary>
internal sealed record DependencyUpdateAuditPackage(string? RangesJson, string? VersionsJson, string? FixedVersion);

/// <summary>R14-2: a repository inventory of the project, as the NuGet audit trigger reads it: its repository, the branch and the commit it
/// was read on, what it knows, its gaps as stored (<c>code:technology=count</c>) and the items of one package.</summary>
internal sealed record DependencyUpdateIntegrationInventory(
    int? RepositoryId, string? Ref, string? CommitSha, ProjectInventoryCoverage Coverage, string? Reason, IReadOnlyList<DependencyUpdateIntegrationItem> Items);

/// <summary>R14-2: one version of the package in a repository inventory, whether a project file names it, and the file it comes from.</summary>
internal sealed record DependencyUpdateIntegrationItem(string Version, bool IsDirect, string? SourcePath);

/// <summary>The rows behind the automatic dependency updates (PLAN-007).</summary>
internal sealed class DependencyUpdateRepository(AppDbContext db)
{
    /// <summary>The open matches of the projects whose setting is on, in an ecosystem this lot writes, on an item an internal repository of
    /// the project holds; since O-23 with or without a fixed version, so one no version fixes yet is told what to do by hand. A batch after
    /// <paramref name="afterMatchId"/>, by id.</summary>
    public Task<List<DependencyUpdateCandidate>> GetCandidatesAsync(
        IReadOnlyCollection<string> ecosystems, long afterMatchId, int take, CancellationToken ct)
    {
        var names = ecosystems.ToArray();
        return db.VulnerabilityMatches.AsNoTracking()
            .Where(match => match.Id > afterMatchId
                            && match.ClosedAt == null
                            && match.Status == VulnerabilityMatchStatus.Affected
                            && names.Contains(match.Ecosystem)
                            && match.Project.DependencyUpdatesEnabled
                            && match.Project.DeletionRequestedAt == null
                            && match.ProjectInventoryItem != null
                            && match.ProjectInventoryItem.SourcePath != null
                            && match.ProjectInventoryItem.ProjectInventory.GitInternalRepoId != null)
            .OrderBy(match => match.Id)
            .Take(take)
            .Select(match => new DependencyUpdateCandidate(
                match.Id, match.OrganizationId, match.ProjectId, match.ProjectInventoryItem!.ProjectInventory.GitInternalRepoId!.Value,
                match.Ecosystem, match.PackageName, match.Version, match.ProjectInventoryItem.SourcePath!,
                match.Advisory.PrimaryCveId ?? match.Advisory.ExternalId, match.FixedVersion))
            .ToListAsync(ct);
    }

    /// <summary>Whether an update of this package from this version already has its branch: one branch per package and version, whatever
    /// target a later pass computes. A major update (R-2) is kept apart: <paramref name="major"/> false counts the patch and minor
    /// branches only, <paramref name="major"/> true the major ones only, so a major branch never stands in for the patch or minor one
    /// a later release makes possible, and the reverse.</summary>
    public Task<bool> HasBranchFromAsync(
        int repositoryId, string ecosystem, string packageName, string fromVersion, bool major, CancellationToken ct) =>
        db.DependencyUpdates.AsNoTracking().AnyAsync(update => update.GitInternalRepoId == repositoryId && update.Ecosystem == ecosystem
            && update.PackageName == packageName && update.FromVersion == fromVersion && update.Branch != null
            && update.IsMajorUpgrade == major, ct);

    /// <summary>The update whose lock refresh run this is, tracked, while it waits for that run; null otherwise.</summary>
    public async Task<DependencyUpdate?> FindOfLockRunAsync(int runId, CancellationToken ct) =>
        (await UpdatesReferencingAsync(runId, ct).ConfigureAwait(false))
            .FirstOrDefault(update => update.LockPipelineRunId == runId && update.Status == DependencyUpdateStatus.LockRefreshing);

    // A run completion reaches three handlers (the QA after a CI run, the pull request after a QA run, the lock files after a
    // lock refresh run), each asking which update the run belongs to by another column. One read, tracked, answers the three: the
    // rows that name the run in any of the three. It is kept for the repository's scope, which is the dispatch of that completion,
    // and dropped with the unsaved changes (their entities are no longer tracked).
    private (int RunId, Task<List<DependencyUpdate>> Updates)? _referencing;

    private Task<List<DependencyUpdate>> ReadReferencingAsync(int runId, CancellationToken ct) =>
        db.DependencyUpdates
            .Where(update => (update.CiPipelineRunId == runId || update.QaPipelineRunId == runId || update.LockPipelineRunId == runId)
                             && update.Branch != null && update.CommitSha != null)
            .ToListAsync(ct);

    private async Task<List<DependencyUpdate>> UpdatesReferencingAsync(int runId, CancellationToken ct)
    {
        if (_referencing is { } known && known.RunId == runId) return await known.Updates.ConfigureAwait(false);
        var updates = ReadReferencingAsync(runId, ct);
        _referencing = (runId, updates);
        return await updates.ConfigureAwait(false);
    }

    /// <summary>The project's pipeline of that name with its owner (the user who saved it last), or null.</summary>
    public Task<DependencyUpdateOwnedPipeline?> FindOwnedPipelineAsync(int projectId, string name, CancellationToken ct) =>
        db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.ProjectId == projectId && pipeline.Name == name)
            .OrderBy(pipeline => pipeline.Id)
            .Select(pipeline => new DependencyUpdateOwnedPipeline(pipeline.Id, pipeline.CreatedByUsername))
            .FirstOrDefaultAsync(ct);

    /// <summary>The owner of a pipeline now, or null when the pipeline is gone.</summary>
    public Task<DependencyUpdateOwnedPipeline?> FindOwnedPipelineAsync(int pipelineId, CancellationToken ct) =>
        db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.Id == pipelineId)
            .Select(pipeline => new DependencyUpdateOwnedPipeline(pipeline.Id, pipeline.CreatedByUsername))
            .FirstOrDefaultAsync(ct);

    /// <summary>Whether the account exists, and whether it is active; null when it does not exist.</summary>
    public Task<bool?> IsUserActiveAsync(string username, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(user => user.Username == username).Select(user => (bool?)user.IsActive).FirstOrDefaultAsync(ct);

    /// <summary>The update of this package and target in this repository, tracked, or null.</summary>
    public Task<DependencyUpdate?> FindAsync(int repositoryId, string ecosystem, string packageName, string targetVersion, CancellationToken ct) =>
        db.DependencyUpdates.FirstOrDefaultAsync(update => update.GitInternalRepoId == repositoryId && update.Ecosystem == ecosystem
                                                           && update.PackageName == packageName && update.TargetVersion == targetVersion, ct);

    /// <summary>The update whose CI run this is, tracked, or null: the run is not one an update launched.</summary>
    public async Task<DependencyUpdate?> FindOfCiRunAsync(int runId, CancellationToken ct) =>
        (await UpdatesReferencingAsync(runId, ct).ConfigureAwait(false)).FirstOrDefault(update => update.CiPipelineRunId == runId);

    /// <summary>R-30: the update whose QA run this is, tracked, or null: the run is not one an update launched.</summary>
    public async Task<DependencyUpdate?> FindOfQaRunAsync(int runId, CancellationToken ct) =>
        (await UpdatesReferencingAsync(runId, ct).ConfigureAwait(false)).FirstOrDefault(update => update.QaPipelineRunId == runId);

    /// <summary>R-30, decision of 2026-12-09: the updates whose CI run is recorded, whose branch was not retired and whose step after a
    /// green CI and QA was not done yet, tracked, oldest first: the rows the completion events of their runs may have missed, and the
    /// ones that need attention and are tried again at each pass.</summary>
    public Task<List<DependencyUpdate>> GetAwaitingReadyAsync(CancellationToken ct) =>
        db.DependencyUpdates
            .Where(update => update.ReadyHandledAt == null && update.BranchRetiredAt == null && update.Branch != null && update.CommitSha != null
                             && update.CiPipelineRunId != null)
            .OrderBy(update => update.Id)
            .ToListAsync(ct);

    /// <summary>Decision of 2026-12-09: the pull request of an update as it stands now (its number, state and merge commit), or null.</summary>
    public Task<DependencyUpdatePullRequest?> GetPullRequestAsync(int pullRequestId, CancellationToken ct) =>
        db.PullRequests.AsNoTracking()
            .Where(request => request.Id == pullRequestId)
            .Select(request => new DependencyUpdatePullRequest(request.Id, request.ExternalId, request.Status, request.MergeCommitSha, request.TargetBranch))
            .FirstOrDefaultAsync(ct);

    /// <summary>R-30: the updates whose branch was not retired yet and whose vulnerability is now closed, tracked, oldest first.</summary>
    public Task<List<DependencyUpdate>> GetResolvedToRetireAsync(CancellationToken ct) =>
        db.DependencyUpdates
            .Where(update => update.BranchRetiredAt == null && update.Branch != null
                             && update.VulnerabilityMatch != null && update.VulnerabilityMatch.ClosedAt != null)
            .OrderBy(update => update.Id)
            .ToListAsync(ct);

    /// <summary>The name of the project, or null when it is gone.</summary>
    public Task<string?> GetProjectNameAsync(int projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(project => project.Id == projectId).Select(project => project.Name).FirstOrDefaultAsync(ct);

    /// <summary>The pipelines of the project that read this repository (or the project's default one).</summary>
    public Task<List<DependencyUpdatePipeline>> GetPipelinesAsync(int projectId, int repositoryId, CancellationToken ct) =>
        db.Pipelines.AsNoTracking()
            .Where(pipeline => pipeline.ProjectId == projectId && (pipeline.SourceRepositoryId == null || pipeline.SourceRepositoryId == repositoryId))
            .OrderBy(pipeline => pipeline.Id)
            .Select(pipeline => new DependencyUpdatePipeline(
                pipeline.Id, pipeline.Name, pipeline.TemplateReferenceName, pipeline.SourceRepositoryId, pipeline.TriggerType, pipeline.YamlDefinition))
            .ToListAsync(ct);

    /// <summary>The latest run of a pipeline on this branch and commit, or null.</summary>
    public Task<DependencyUpdateRunRow?> FindRunAsync(int pipelineId, string branch, string commit, CancellationToken ct) =>
        db.PipelineRuns.AsNoTracking()
            .Where(run => run.PipelineId == pipelineId && run.BranchName == branch && run.CommitHash == commit)
            .OrderByDescending(run => run.Id)
            .Select(run => new DependencyUpdateRunRow(run.Id, run.Status))
            .FirstOrDefaultAsync(ct);

    /// <summary>The latest run of each wanted pipeline, branch and commit, in one query for the whole page (never one per row). Keyed by
    /// pipeline and branch, as the update rows name them; a wanted run that does not exist is absent. The query reads a superset (the
    /// pipelines, branches and commits asked for), and only the exact triples count.</summary>
    public async Task<Dictionary<(int PipelineId, string Branch), DependencyUpdateRunRow>> FindLatestRunsAsync(
        IReadOnlyCollection<(int PipelineId, string Branch, string Commit)> wanted, CancellationToken ct)
    {
        if (wanted.Count == 0) return [];
        var pipelineIds = wanted.Select(item => item.PipelineId).Distinct().ToArray();
        var branches = wanted.Select(item => item.Branch).Distinct().ToArray();
        var commits = wanted.Select(item => item.Commit).Distinct().ToArray();
        var runs = await db.PipelineRuns.AsNoTracking()
            .Where(run => pipelineIds.Contains(run.PipelineId) && branches.Contains(run.BranchName!) && commits.Contains(run.CommitHash!))
            .Select(run => new { run.Id, run.PipelineId, run.BranchName, run.CommitHash, run.Status })
            .ToListAsync(ct).ConfigureAwait(false);
        var found = new Dictionary<(int, string), DependencyUpdateRunRow>();
        foreach (var (pipelineId, branch, commit) in wanted)
        {
            var latest = runs.Where(run => run.PipelineId == pipelineId && run.BranchName == branch && run.CommitHash == commit)
                .OrderByDescending(run => run.Id).FirstOrDefault();
            if (latest is not null) found[(pipelineId, branch)] = new DependencyUpdateRunRow(latest.Id, latest.Status);
        }

        return found;
    }

    /// <summary>The updates still waiting for their lock refresh run (<see cref="DependencyUpdateStatus.LockRefreshing"/>) with a branch
    /// and a commit, tracked, oldest first: the rows the run's completion event may have missed.</summary>
    public Task<List<DependencyUpdate>> GetLockRefreshingAsync(CancellationToken ct) =>
        db.DependencyUpdates
            .Where(update => update.Status == DependencyUpdateStatus.LockRefreshing && update.Branch != null && update.CommitSha != null)
            .OrderBy(update => update.Id)
            .ToListAsync(ct);

    /// <summary>The outcome of each run asked for, in one query: a run that ended Success with failing tests reads
    /// <see cref="PipelineStatus.Rejected"/>, as its completion event does. A run that does not exist is absent.</summary>
    public async Task<Dictionary<int, PipelineStatus>> GetRunStatusesAsync(IReadOnlyCollection<int> runIds, CancellationToken ct)
    {
        var ids = runIds.ToArray();
        var runs = await db.PipelineRuns.AsNoTracking()
            .Where(run => ids.Contains(run.Id))
            .Select(run => new { run.Id, run.Status, run.ResultRefused })
            .ToListAsync(ct).ConfigureAwait(false);
        return runs.ToDictionary(run => run.Id, run => run.Status.OutcomeOf(run.ResultRefused));
    }

    /// <summary>The names of pipelines by id; a deleted pipeline is absent.</summary>
    public Task<Dictionary<int, string>> GetPipelineNamesAsync(IReadOnlyCollection<int> pipelineIds, CancellationToken ct)
    {
        var ids = pipelineIds.ToArray();
        return db.Pipelines.AsNoTracking().Where(pipeline => ids.Contains(pipeline.Id)).ToDictionaryAsync(pipeline => pipeline.Id, pipeline => pipeline.Name, ct);
    }

    /// <summary>The updates of a project, newest first, at most <paramref name="take"/>.</summary>
    public Task<List<DependencyUpdate>> GetOfProjectAsync(int projectId, int take, CancellationToken ct) =>
        db.DependencyUpdates.AsNoTracking()
            .Where(update => update.ProjectId == projectId)
            .OrderByDescending(update => update.UpdatedAt).ThenByDescending(update => update.Id)
            .Take(take)
            .ToListAsync(ct);

    /// <summary>The project's setting, or null when the project does not exist.</summary>
    public Task<bool?> GetEnabledAsync(int projectId, CancellationToken ct) =>
        db.Projects.AsNoTracking().Where(project => project.Id == projectId)
            .Select(project => (bool?)project.DependencyUpdatesEnabled).FirstOrDefaultAsync(ct);

    /// <summary>Writes the project's setting. False when the project does not exist.</summary>
    public async Task<bool> SetEnabledAsync(int projectId, bool enabled, DateTime now, CancellationToken ct)
    {
        var project = await db.Projects.FirstOrDefaultAsync(candidate => candidate.Id == projectId, ct).ConfigureAwait(false);
        if (project is null) return false;
        project.DependencyUpdatesEnabled = enabled;
        project.UpdatedAt = now;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>O-23: the run with its project when that project exists, is not being deleted and has its automatic updates on; null otherwise.</summary>
    public Task<DependencyUpdateAuditRun?> FindAuditRunAsync(int runId, CancellationToken ct) =>
        db.PipelineRuns.AsNoTracking()
            .Where(run => run.Id == runId && run.Pipeline.Project != null && run.Pipeline.Project.DependencyUpdatesEnabled
                          && run.Pipeline.Project.DeletionRequestedAt == null)
            .Select(run => new DependencyUpdateAuditRun(
                run.Pipeline.Project!.Id, run.Pipeline.Project.OrganizationId, run.Pipeline.Project.Name, run.PipelineId, run.Pipeline.SourceRepositoryId,
                run.BranchName, run.Pipeline.Project.DefaultBranch))
            .FirstOrDefaultAsync(ct);

    /// <summary>O-23: the log lines of the run that name a NuGet audit code, in log order, at most <paramref name="take"/>.</summary>
    public Task<List<string>> GetAuditLinesAsync(int runId, int take, CancellationToken ct) =>
        db.TaskLogs.AsNoTracking()
            .Where(log => log.Task.PipelineRunId == runId && log.Message.Contains("NU190"))
            .OrderBy(log => log.Id)
            .Select(log => log.Message)
            .Take(take)
            .ToListAsync(ct);

    /// <summary>O-23: whether the project has an open match on this package at this version (name as the watch spells it).</summary>
    public Task<bool> HasOpenMatchAsync(int projectId, string ecosystem, string packageName, string version, CancellationToken ct) =>
        db.VulnerabilityMatches.AsNoTracking().AnyAsync(match => match.ProjectId == projectId && match.ClosedAt == null
            && match.Ecosystem == ecosystem && match.PackageName == packageName && match.Version == version, ct);

    /// <summary>R14-2: the repository inventories of the project (those of <paramref name="repositoryId"/> when the run names its repository),
    /// each with the items of the package (name as the watch spells it). Each was read on its repository's default branch, given as its
    /// <see cref="DependencyUpdateIntegrationInventory.Ref"/>: whether that is the integration branch is the caller's to judge.</summary>
    public Task<List<DependencyUpdateIntegrationInventory>> GetRepositoryInventoriesAsync(
        int projectId, int? repositoryId, string ecosystem, string packageName, CancellationToken ct) =>
        db.ProjectInventories.AsNoTracking()
            .Where(inventory => inventory.ProjectId == projectId && inventory.Origin == ProjectInventoryOrigin.Repository
                                && (repositoryId == null || inventory.GitInternalRepoId == repositoryId))
            .OrderBy(inventory => inventory.Id)
            .Select(inventory => new DependencyUpdateIntegrationInventory(
                inventory.GitInternalRepoId, inventory.Ref, inventory.CommitSha, inventory.Coverage, inventory.Reason,
                inventory.Items.Where(item => item.Ecosystem == ecosystem && item.PackageName == packageName)
                    .OrderBy(item => item.Id)
                    .Select(item => new DependencyUpdateIntegrationItem(item.Version, item.IsDirect, item.SourcePath)).ToList()))
            .ToListAsync(ct);

    /// <summary>O-23: the advisory of that id (or alias) as the watch holds it, with the fixed version of the package; null when the watch
    /// does not hold it yet.</summary>
    public Task<DependencyUpdateAuditAdvisory?> FindAuditAdvisoryAsync(string advisoryId, string ecosystem, string packageName, CancellationToken ct) =>
        db.VulnerabilityAdvisories.AsNoTracking()
            .Where(advisory => advisory.WithdrawnAt == null && (advisory.ExternalId == advisoryId || advisory.Aliases.Contains(advisoryId)))
            .OrderBy(advisory => advisory.Id)
            .Select(advisory => new DependencyUpdateAuditAdvisory(
                advisory.MatchedModifiedAt == advisory.ModifiedAt,
                advisory.AffectedPackages.Where(package => package.Ecosystem == ecosystem && package.PackageName == packageName)
                    .OrderBy(package => package.Id)
                    .Select(package => new DependencyUpdateAuditPackage(package.RangesJson, package.VersionsJson, package.FixedVersion)).ToList()))
            .FirstOrDefaultAsync(ct);

    public void Add(DependencyUpdate update) => db.DependencyUpdates.Add(update);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    /// <summary>Forgets what a failed save left tracked, so the next candidate does not try to save it again.</summary>
    public void DiscardUnsavedChanges()
    {
        _referencing = null;
        foreach (var entry in db.ChangeTracker.Entries().Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
            entry.State = EntityState.Detached;
    }
}
