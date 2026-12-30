// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Extensions;
using Aetheus.Back.Services;
using Microsoft.Extensions.Options;

namespace Aetheus.Back.Components.Git;

/// <summary>Creates a repository hosted by Aetheus: its folder on disk, then its row, its connection and the audit line, together
/// or not at all.</summary>
public sealed class GitRepositoryCreator(
    IGitLightRepository repositories,
    IGitRepository connections,
    IGitLightCliService cli,
    IExternalMirrorGate gate,
    IDbTransactionScope transaction,
    IAuditService audit,
    IOptions<GitLightOptions> options,
    ILogger<GitRepositoryCreator> logger)
{
    /// <param name="adoptFolder">A folder already on disk becomes the repository's, with the history it holds. False refuses it
    /// (409): it is what a removal that could not finish left, and nobody asked for its history.</param>
    public async Task<GitInternalRepo> CreateAsync(
        CreateGitLightRepoRequest request, bool isConfiguration, bool adoptFolder, CancellationToken ct = default)
    {
        // Guard the FK before touching disk: an unknown ProjectId otherwise surfaces as a raw
        // 23503 foreign-key violation (HTTP 500) at SaveChangesAsync - and only after a bare
        // repo has already been created on disk. Fail clean (404) and early instead.
        if (!await repositories.ProjectExistsAsync(request.ProjectId, ct).ConfigureAwait(false))
            throw new NotFoundException($"Project {request.ProjectId} not found.");

        // Under the project's gate, as a removal is: one that has stored its rows and not yet deleted its folder would delete
        // the new repository's.
        return await gate.RunAsync(
            request.ProjectId, token => CreateUnderGateAsync(request, isConfiguration, adoptFolder, token), ct).ConfigureAwait(false);
    }

    private async Task<GitInternalRepo> CreateUnderGateAsync(
        CreateGitLightRepoRequest request, bool isConfiguration, bool adoptFolder, CancellationToken ct)
    {
        var slug = GitLightMapper.GenerateSlug(request.Name);
        if (await repositories.FindBySlugAsync(request.ProjectId, slug, ct).ConfigureAwait(false) is not null)
            throw new ConflictException($"This project already has a repository named '{slug}'.");
        var folder = GitRepoPathResolver.TryResolve(options.Value.RepositoriesPath, request.ProjectId, slug)
            ?? throw new BadRequestException("Invalid repository path.");
        var alreadyThere = Directory.Exists(folder);
        if (alreadyThere && !adoptFolder)
            throw new ConflictException(
                $"The server's disk already holds a folder {RepositoryFolder.Name(folder)}, left by a former repository of this name: "
                + "a new repository would take over its history. Nothing changed: choose another name.");

        var fallbackBranch = await repositories.GetProjectDefaultBranchAsync(request.ProjectId, ct).ConfigureAwait(false);
        var defaultBranch = !string.IsNullOrWhiteSpace(request.DefaultBranch) ? request.DefaultBranch
            : !string.IsNullOrWhiteSpace(fallbackBranch) ? fallbackBranch
            : "main";
        var repository = new GitInternalRepo
        {
            ProjectId = request.ProjectId,
            Name = request.Name,
            Slug = slug,
            Description = request.Description,
            DefaultBranch = defaultBranch,
            IsConfiguration = isConfiguration
        };
        try
        {
            await cli.InitBareRepoAsync(folder, defaultBranch, ct).ConfigureAwait(false);
            await transaction.ExecuteInTransactionAsync(() => StoreAsync(repository, ct), ct).ConfigureAwait(false);
        }
        catch when (!alreadyThere)
        {
            // Made a moment ago, under the gate, and empty: left there, it would refuse the next attempt.
            RepositoryFolder.DeleteOrName(folder, logger);
            throw;
        }
        return repository;
    }

    private async Task StoreAsync(GitInternalRepo repository, CancellationToken ct)
    {
        await repositories.AddAsync(repository, ct).ConfigureAwait(false);
        // Every hosted repository has its own connection, which its pull requests and branch policies hang on.
        var connection = new GitConnection
        {
            ProjectId = repository.ProjectId,
            ProviderType = GitProviderType.AetheusGit,
            OwnerOrGroup = repository.ProjectId.ToString(),
            RepositoryName = repository.Slug,
            AutoSyncEnabled = false
        };
        await connections.AddConnectionAsync(connection, ct).ConfigureAwait(false);
        repository.GitConnectionId = connection.Id;
        await repositories.SaveChangesAsync(ct).ConfigureAwait(false);
        await audit.LogAsync("Created", "GitInternalRepo", repository.Id, $"{repository.Name} ({repository.Slug})", ct).ConfigureAwait(false);
    }
}
