// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Git.Events;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>Reads the <c>.pipeline/</c> definitions of the commit a branch now points at and upserts
/// them. The one place that decides how a moved branch updates the stored definitions, so a client
/// push and a branch the server moved itself (post-deployment advance, merged pull request) cannot
/// drift apart: the scheduler reads the cron of the stored definition, so a branch that moved
/// without this running leaves its schedules and trigger types stale.</summary>
internal sealed class PipelineDefinitionSynchronizer(
    IPipelineService pipelineService,
    IGitLightCliService cli,
    IGitLightService repositories,
    PipelineRunNotificationPublisher notifications,
    ILogger<PipelineDefinitionSynchronizer> logger)
{
    public async Task SyncAsync(IGitRefUpdatesEvent moved, GitRefUpdate update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(moved);
        ArgumentNullException.ThrowIfNull(update);
        try
        {
            if (moved.ProjectId == 0 || moved.DiskPath.Length == 0) return;
            if (await IsExternalMirrorAsync(moved, ct).ConfigureAwait(false))
            {
                logger.LogInformation(
                    "Ref {Reference} of {Repo} moved on the mirror of an external repository: its .pipeline/ is never synced (import it explicitly)",
                    update.Reference, moved.RepositoryName);
                return;
            }

            // Carried over verbatim, including its flaw: a non-branch ref (a tag) is sliced at the
            // length of "refs/heads/" anyway and yields a nonsense source branch. Left as-is so this
            // stays a move; fixing it here would hide a behaviour change inside a refactor.
            var sourceBranch = update.Reference["refs/heads/".Length..];
            var tree = await cli.GetTreeAsync(moved.DiskPath, update.NewObjectId, ".pipeline", ct).ConfigureAwait(false);
            var yamlFiles = tree.Where(entry => entry.Name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                                          || entry.Name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)).ToList();
            if (yamlFiles.Count == 0) return;

            foreach (var file in yamlFiles)
                await SyncFileAsync(moved, update, sourceBranch, file.Name, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Failed to sync pipelines from .pipeline/ for repo {Repo}", moved.RepositoryName);
            await ReportSyncFailureAsync(moved, update, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One definition file is synchronized on its own: a file that cannot be (a new pipeline with no
    /// resolvable owner, a refused update, a failed read or write) is reported to the subscribers for that file
    /// alone and never stops the others, which are still created or updated.</summary>
    private async Task SyncFileAsync(
        IGitRefUpdatesEvent moved, GitRefUpdate update, string sourceBranch, string fileName, CancellationToken ct)
    {
        try
        {
            var blob = await cli.GetBlobAsync(
                moved.DiskPath, update.NewObjectId, $".pipeline/{fileName}", ct).ConfigureAwait(false);
            if (blob is null || string.IsNullOrWhiteSpace(blob.Content)) return;

            var definition = YamlParsingHelper.ParseAndValidate(blob.Content, out var parseError, logger);
            if (definition is null)
            {
                logger.LogWarning(
                    "Invalid pipeline YAML in .pipeline/{File} for repo {Repo}: {Error}",
                    fileName, moved.RepositoryName, parseError);
                await ReportInvalidDefinitionAsync(moved, update, sourceBranch, fileName, parseError, ct).ConfigureAwait(false);
                return;
            }

            var pipelineName = string.IsNullOrWhiteSpace(definition.Name)
                ? Path.GetFileNameWithoutExtension(fileName)
                : definition.Name;

            if (await pipelineService.IsPipelineNameOwnedByAnotherProjectAsync(pipelineName, moved.ProjectId, ct)
                    .ConfigureAwait(false))
            {
                logger.LogInformation(
                    "Pipeline '{Name}' of {Commit}:.pipeline/{File} was not created in project {ProjectId}: a pipeline of that name belongs to another project",
                    pipelineName, update.NewObjectId, fileName, moved.ProjectId);
                await ReportNameOfAnotherProjectAsync(moved, update, sourceBranch, fileName, pipelineName, ct)
                    .ConfigureAwait(false);
                return;
            }

            await pipelineService.UpsertPipelineFromYamlAsync(
                pipelineName, blob.Content, moved.ProjectId, definition.Trigger, ct,
                sourceBranch, moved.DefaultBranch, moved.GitRepoId, moved.PusherUsername).ConfigureAwait(false);
            logger.LogInformation(
                "Synced pipeline '{Name}' from {Commit}:.pipeline/{File}",
                pipelineName, update.NewObjectId, fileName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex, "Failed to sync .pipeline/{File} for repo {Repo}; the other definitions are still synced",
                fileName, moved.RepositoryName);
            await ReportFileSyncFailureAsync(moved, update, sourceBranch, fileName, ex, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Decision 2026-11-10 (points 4 and 5): the mirror of an external repository is untrusted, whoever can
    /// push to the external repository writes it, so a ref that moves on it (a push through Aetheus's Git transport,
    /// which the next forced fetch erases, or a server-side move) never creates or updates a stored definition. The
    /// explicit import is the one way a mirror's <c>.pipeline/</c> file enters Aetheus.</summary>
    private async Task<bool> IsExternalMirrorAsync(IGitRefUpdatesEvent moved, CancellationToken ct)
    {
        var projectRepositories = await repositories.GetAccessibleRepositoriesAsync([moved.ProjectId], ct)
            .ConfigureAwait(false);
        return projectRepositories.Exists(repository => repository.Id == moved.GitRepoId && repository.IsExternalMirror);
    }

    /// <summary>Recette R-49: a pushed file that cannot be read used to be skipped with a server log line
    /// only. The pipeline keeps the definition it had (nothing is written for the file), and the project's
    /// subscribers are told which file, at which commit, and the parser's own message (it names the line
    /// and column). The push itself is never blocked, and a failure to tell must not stop the other
    /// files.</summary>
    private Task ReportInvalidDefinitionAsync(
        IGitRefUpdatesEvent moved, GitRefUpdate update, string sourceBranch, string fileName, string? parseError,
        CancellationToken ct)
        => NotifyBestEffortAsync(
            moved, update, sourceBranch, fileName,
            $".pipeline/{fileName} cannot be read, so the stored pipeline was not updated (a run of it reads this same file and is refused): {parseError}",
            ct);

    /// <summary>Recette R-8: one pushed file could not be synchronized (the production incident of 2026-11-19: a
    /// new pipeline whose owner could not be resolved). Its own message, naming the pipeline and the cause, is
    /// carried to the subscribers; the other files are not affected.</summary>
    private Task ReportFileSyncFailureAsync(
        IGitRefUpdatesEvent moved, GitRefUpdate update, string sourceBranch, string fileName, Exception failure,
        CancellationToken ct)
        => NotifyBestEffortAsync(
            moved, update, sourceBranch, fileName,
            $".pipeline/{fileName} could not be synchronized for repository {moved.RepositoryName}, so the stored pipeline was not updated: {failure.Message}",
            ct);

    /// <summary>Recette R-20: a copied repository brought the <c>.pipeline/</c> files of the project it was copied from
    /// (production: AtlasTest received the atlas-* pipelines, its scheduled nightly included). A definition whose
    /// pipeline name already belongs to another project of the same organization creates nothing here; the subscribers are told how to create
    /// it anyway. The other project is never named: the pusher may have no access to it.</summary>
    private Task ReportNameOfAnotherProjectAsync(
        IGitRefUpdatesEvent moved, GitRefUpdate update, string sourceBranch, string fileName, string pipelineName,
        CancellationToken ct)
        => NotifyBestEffortAsync(
            moved, update, sourceBranch, fileName,
            $"pipeline '{pipelineName}' of .pipeline/{fileName} was not created: a pipeline of that name belongs to another project (the file probably came with a copy of its repository). Rename the pipeline (name: in the YAML, or the file name) to create it in this project.",
            ct);

    /// <summary>Recette R-49: the whole sync of a ref failed (Git read, database write). The subscribers
    /// are told which repository, ref and commit, and the exception's message, instead of a server log
    /// line only.</summary>
    private Task ReportSyncFailureAsync(
        IGitRefUpdatesEvent moved, GitRefUpdate update, Exception failure, CancellationToken ct)
    {
        const string headsPrefix = "refs/heads/";
        var reference = update.Reference.StartsWith(headsPrefix, StringComparison.Ordinal)
            ? update.Reference[headsPrefix.Length..]
            : update.Reference;
        return NotifyBestEffortAsync(
            moved, update, reference, moved.RepositoryName,
            $"the pipelines of .pipeline/ could not be synchronized for repository {moved.RepositoryName}, so the stored pipelines were not updated: {failure.Message}",
            ct);
    }

    private async Task NotifyBestEffortAsync(
        IGitRefUpdatesEvent moved, GitRefUpdate update, string reference, string subject, string reason,
        CancellationToken ct)
    {
        if (moved.ProjectId == 0) return;
        try
        {
            await notifications.PublishDefinitionRefusedAsync(
                moved.ProjectId, subject, reference, update.NewObjectId, reason, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mandatory catch: telling is best effort; the remaining files must still be synced and a push
            // already written must not be reported failed.
            logger.LogWarning(ex, "The refusal of {Subject} of repo {Repo} could not be notified", subject, moved.RepositoryName);
        }
    }
}
