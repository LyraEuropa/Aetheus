// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.ServiceConnections;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Extensions;
using Aetheus.Back.Services;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.Pipelines;

public sealed class GitRepositoryDeletionService(
    IGitLightRepository repositories,
    IGitRepository connections,
    IServiceConnectionRepository credentials,
    IRepositoryPipelineReader pipelines,
    IProjectPipelineUsageRepository usage,
    IExternalMirrorGate gate,
    IDbTransactionScope transaction,
    IAuditService audit,
    IOptions<GitLightOptions> options,
    ILogger<GitRepositoryDeletionService> logger) : IGitRepositoryDeletionService
{
    public async Task<RepositoryRemovalDto?> DeleteAsync(int id, CancellationToken ct = default) =>
        await repositories.FindByIdAsync(id, ct).ConfigureAwait(false) is { ProjectId: var projectId }
            ? await gate.RunAsync(projectId, token => DeleteUnderGateAsync(id, token), ct).ConfigureAwait(false)
            : null;

    private async Task<RepositoryRemovalDto?> DeleteUnderGateAsync(int id, CancellationToken ct)
    {
        // Read again: the wait may have seen it change or go.
        if (await repositories.ReloadWithConnectionAsync(id, ct).ConfigureAwait(false) is not { } repository) return null;
        var (projectId, slug) = (repository.ProjectId, repository.Slug);
        var folder = GitRepoPathResolver.TryResolve(options.Value.RepositoriesPath, projectId, slug)
            ?? throw new BadRequestException("Invalid repository path.");
        await EnsureNothingReadsItAsync(repository, ct).ConfigureAwait(false);

        await transaction.ExecuteInTransactionAsync(() => RemoveRowsAsync(repository, ct), ct).ConfigureAwait(false);

        // The folder goes last: a refusal of the database leaves the repository whole.
        if (RepositoryFolder.DeleteOrName(folder, logger) is not { } left) return new RepositoryRemovalDto();
        // Stored already: a caller who went away does not keep the line from being written.
        await audit.LogAsync("FolderLeftOnDisk", "GitInternalRepo", id, left, CancellationToken.None).ConfigureAwait(false);
        return new RepositoryRemovalDto { Warning = RepositoryFolder.Warning(left) };
    }

    private async Task EnsureNothingReadsItAsync(GitInternalRepo repository, CancellationToken ct)
    {
        var source = await repositories.GetProjectRepositorySourceAsync(repository.ProjectId, ct).ConfigureAwait(false);
        if (repository.GitConnectionId is { } connectionId && source?.GitConnectionId == connectionId)
            throw new ConflictException(
                $"'{repository.Name}' is the mirror of the external repository this project takes its source from: detach the external "
                + "repository instead. Nothing changed.");

        if (repository.IsConfiguration)
            throw new ConflictException(
                $"'{repository.Name}' is the configuration repository of this project: its deployments read their files from it first. "
                + "Designate another one, or take that role from it, first. Nothing changed.");

        var readers = await pipelines.GetReadersAsync(repository.ProjectId, repository.Id, repository.Slug, ct).ConfigureAwait(false);
        if (readers.Count > 0)
            throw new ConflictException(
                $"'{repository.Name}' is read by {(readers.Count == 1 ? "pipeline" : "pipelines")} "
                + $"{string.Join(", ", readers.Select(name => $"'{name}'"))}: bind {(readers.Count == 1 ? "it" : "them")} to another "
                + "repository, or delete the pipeline, first. Nothing changed.");

        // A run may have taken its workspace from it before its pipeline was bound elsewhere.
        if (await usage.HasUnfinishedRunAsync(repository.ProjectId, ct).ConfigureAwait(false))
            throw new ConflictException(
                $"A run of this project is not finished, and may still read '{repository.Name}': wait for it or cancel it, then delete the "
                + "repository. Nothing changed.");
    }

    private async Task RemoveRowsAsync(GitInternalRepo repository, CancellationToken ct)
    {
        var (id, name, connection) = (repository.Id, repository.Name, repository.GitConnection);
        await repositories.RemoveAsync(repository, ct).ConfigureAwait(false);
        if (connection is not null)
        {
            // Its pull requests and branch policies go with it (cascade).
            // The mirror of an external repository was read with a credential made for it alone.
            var credentialId = connection.ProviderType == GitProviderType.AetheusGit ? null : connection.ServiceConnectionId;
            await connections.RemoveConnectionAsync(connection, ct).ConfigureAwait(false);
            if (credentialId is { } key && await credentials.FindAsync(key, ct).ConfigureAwait(false) is { } credential)
                await credentials.RemoveAsync(credential, ct).ConfigureAwait(false);
        }
        await audit.LogAsync("Deleted", "GitInternalRepo", id, name, ct).ConfigureAwait(false);
    }
}
