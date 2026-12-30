// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Components.ServiceConnections;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Npgsql;

namespace Aetheus.Back.Components.ExternalRepos;

/// <summary>
/// Points a project's external repository at another address (a repository that moved or was renamed) in place. Detaching and
/// attaching again would not do: it removes the mirror's row, with what hangs on it (pull requests, branch rules, the pipelines
/// that name it), and beside an internal repository the new mirror would come back as an additional source.
/// </summary>
/// <remarks>
/// The new repository is cloned beside the mirror and checked, then takes its place, whatever the names: until the change is
/// stored, everything can be put back. A pipeline that names the mirror by its slug is refused, never rewritten: the definition
/// that runs lives in a git repository, whose commit cannot join the database's transaction.
/// </remarks>
public sealed class ExternalRepoRepointService(
    IProjectRepository projectRepo,
    IGitLightRepository lightRepo,
    IServiceConnectionRepository serviceConnectionRepo,
    IExternalRepoMirrorService mirror,
    IExternalMirrorGate gate,
    IGitLightCliService cli,
    IProjectPipelineUsageReader pipelines,
    IExternalRepoService externalRepos,
    IEncryptionService encryption,
    IDbTransactionScope transaction,
    IAuditService audit,
    IEntityChangeNotifier notifier,
    IHttpContextAccessor httpContextAccessor,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ILogger<ExternalRepoRepointService> logger) : IExternalRepoRepointService
{
    public async Task<ExternalRepoDto> RepointAsync(int projectId, string repositoryUrl, CancellationToken ct = default)
    {
        var address = PublicRepositoryAddress.Parse(repositoryUrl);
        return await gate.RunAsync(projectId, token => RepointAsync(projectId, address, token), ct).ConfigureAwait(false);
    }

    private async Task<ExternalRepoDto> RepointAsync(int projectId, PublicRepositoryAddress address, CancellationToken ct)
    {
        var project = await projectRepo.FindProjectAsync(projectId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Project {projectId} not found.");
        var repositories = await lightRepo.GetByProjectAsync(projectId, ct).ConfigureAwait(false);
        var (connection, mirrorRepo) = await FindAttachedAsync(project, repositories, ct).ConfigureAwait(false);
        if (IsSameAddress(connection, address))
            return await ReadAsync(projectId, ct).ConfigureAwait(false);

        // Everything that can be refused is, before anything is cloned.
        var credentialRow = await EnsureAnonymousReadAsync(connection, ct).ConfigureAwait(false);
        var credentialName = credentialRow is null ? null : await ExternalCredentialName.ReserveAsync(
            serviceConnectionRepo, address.OwnerOrGroup, address.RepositoryName, credentialRow.Name, ct).ConfigureAwait(false);
        var slug = ChooseSlug(address, repositories.Where(repo => repo.Id != mirrorRepo.Id));
        var sources = await pipelines.GetNamedSourcesAsync(projectId, ct).ConfigureAwait(false);
        EnsureNoneNamesTheFormerSlug(sources, mirrorRepo.Slug, slug);
        await EnsureNoRunAsync(projectId, ct).ConfigureAwait(false);
        var (reachable, error) = await mirror.TestConnectivityAsync(
            address.Provider, address.BaseUrl, address.OwnerOrGroup, address.RepositoryName, GitAuthType.HttpsToken,
            new GitCredentialPayload { AuthType = GitAuthType.HttpsToken }, ct).ConfigureAwait(false);
        if (!reachable)
            throw new BadRequestException($"Could not reach the external repository: {error}");

        var former = Address(connection);
        var directories = new MirrorSwitch(
            mirror.ResolveMirrorPath(projectId, mirrorRepo.Slug), mirror.ResolveMirrorPath(projectId, slug), logger);
        try
        {
            await CloneAsync(address, directories.StagedPath, sources, slug, ct).ConfigureAwait(false);
            // A clone can last minutes: a run launched meanwhile reads the former mirror.
            await EnsureNoRunAsync(projectId, ct).ConfigureAwait(false);
            directories.Apply();

            connection.ProviderType = address.Provider;
            connection.BaseUrl = address.BaseUrl;
            connection.OwnerOrGroup = address.OwnerOrGroup;
            connection.RepositoryName = address.RepositoryName;
            mirrorRepo.Name = address.RepositoryName;
            mirrorRepo.Slug = slug;
            await mirror.RecordFetchAsync(connection, mirrorRepo, ct).ConfigureAwait(false);
            if (credentialRow is not null) credentialRow.Name = credentialName!;
            await StoreAsync(project, connection, mirrorRepo, former, ct).ConfigureAwait(false);
        }
        catch
        {
            directories.Undo();
            throw;
        }

        // Stored and audited: from here nothing may turn the change into a failure.
        var left = directories.RemoveFormer();
        await notifier.BroadcastAsync(ResourceType.Project, projectId, EntityChangeOps.Updated, ct, project.OrganizationId)
            .ConfigureAwait(false);
        return await ReadAsync(projectId, ct).ConfigureAwait(false) with
        {
            Warning = left is null ? null : $"The former mirror ({left}) could not be deleted from the server's disk. Nothing reads it any more."
        };
    }

    private async Task CloneAsync(
        PublicRepositoryAddress address, string path, List<PipelineNamedSource> sources, string slug, CancellationToken ct)
    {
        var error = await mirror.CloneAsync(
            address.Provider, address.BaseUrl, address.OwnerOrGroup, address.RepositoryName, path, ct).ConfigureAwait(false);
        if (error is not null)
            throw new BadRequestException($"The new repository could not be mirrored, nothing changed: {error}");
        var defaultBranch = await cli.DetectDefaultBranchAsync(path, ct).ConfigureAwait(false)
            ?? throw new BadRequestException("The new repository holds no commit on a default branch, nothing changed: push its branches first.");

        var branches = await cli.GetBranchesAsync(path, defaultBranch, ct).ConfigureAwait(false);
        var lost = sources.Where(source => IsSlug(source.Repository, slug) && source.Branch is not null
            && !branches.Exists(branch => branch.Name == source.Branch)).ToList();
        if (lost.Count > 0)
            throw new ConflictException(
                $"The new repository has no branch {Names(lost.Select(source => source.Branch!))}, which pipeline "
                + $"{Names(lost.Select(source => source.Pipeline))} takes its workspace from (source: branch:). Push that branch "
                + "there, or change the definition. Nothing changed.");
    }

    /// <summary>The project, the connection, the mirror, the credential's name and the audit line, together or not at all.</summary>
    private async Task StoreAsync(
        Project project, GitConnection connection, GitInternalRepo mirrorRepo, string former, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        connection.UpdatedAt = now;
        mirrorRepo.UpdatedAt = now;
        if (project.GitConnectionId == connection.Id)
        {
            project.RepositoryUrl = MirrorCloneUrl.Build(configuration, httpContextAccessor.HttpContext, project.Id, mirrorRepo.Slug);
            project.DefaultBranch = mirrorRepo.DefaultBranch;
            project.UpdatedAt = now;
        }
        try
        {
            await transaction.ExecuteInTransactionAsync(async () =>
            {
                // One context behind the repositories: this is one save.
                await projectRepo.SaveChangesAsync(ct).ConfigureAwait(false);
                await audit.LogAsync("Repointed", "ExternalRepo", connection.Id, $"{former} -> {Address(connection)}", ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_ServiceConnections_Name"
        })
        {
            // Taken between the check and the save.
            throw ExternalCredentialName.Taken($"git-{connection.OwnerOrGroup}-{connection.RepositoryName}");
        }
    }

    private async Task<(GitConnection Connection, GitInternalRepo Mirror)> FindAttachedAsync(
        Project project, List<GitInternalRepo> repositories, CancellationToken ct)
    {
        var connectionId = project.GitConnectionId
            ?? repositories.FirstOrDefault(GitLightMapper.IsAdditionalSource)?.GitConnectionId;
        // The list is read without tracking: the row that is changed is read again by its id.
        var mirrorId = connectionId is null ? null : repositories.FirstOrDefault(repo => repo.GitConnectionId == connectionId)?.Id;
        var mirrorRepo = mirrorId is { } id ? await lightRepo.ReloadWithConnectionAsync(id, ct).ConfigureAwait(false) : null;
        return mirrorRepo?.GitConnection is { } connection
            ? (connection, mirrorRepo)
            : throw new ConflictException("This project has no external repository attached.");
    }

    /// <summary>A stored credential was given for the former repository: it is never sent to another one.</summary>
    private async Task<ServiceConnection?> EnsureAnonymousReadAsync(GitConnection connection, CancellationToken ct)
    {
        var row = connection.ServiceConnectionId is { } id
            ? await serviceConnectionRepo.FindAsync(id, ct).ConfigureAwait(false)
            : null;
        var credential = row is null ? null : GitCredentialPayload.TryParse(encryption.DecryptValue(row.EncryptedPayload));
        if (connection.WriteEnabled || (row is not null && credential is null)
            || !string.IsNullOrEmpty(credential?.Token) || !string.IsNullOrEmpty(credential?.PrivateKeyPem))
            throw new ConflictException(
                "This external repository is read with a credential or written to: only a public repository read anonymously "
                + "can be pointed at another address. Detach it, then attach the new one with its own credential.");
        return row;
    }

    private static void EnsureNoneNamesTheFormerSlug(List<PipelineNamedSource> sources, string formerSlug, string slug)
    {
        if (IsSlug(formerSlug, slug)) return;
        var broken = sources.Where(source => IsSlug(source.Repository, formerSlug)).ToList();
        if (broken.Count > 0)
            throw new ConflictException(
                $"Pipeline {Names(broken.Select(source => source.Pipeline))} takes its workspace from '{formerSlug}' "
                + $"(source: repository:), which becomes '{slug}'. Write '{slug}' in the definition first, then try again. Nothing changed.");
    }

    private async Task EnsureNoRunAsync(int projectId, CancellationToken ct)
    {
        if (await pipelines.HasUnfinishedRunAsync(projectId, ct).ConfigureAwait(false))
            throw new ConflictException(
                "A run of this project is queued or running, and it reads the former repository: wait for it to end, or cancel it. Nothing changed.");
    }

    private static bool IsSameAddress(GitConnection connection, PublicRepositoryAddress address) =>
        connection.ProviderType == address.Provider
        && string.Equals(connection.BaseUrl ?? string.Empty, address.BaseUrl ?? string.Empty, StringComparison.OrdinalIgnoreCase)
        && string.Equals(connection.OwnerOrGroup, address.OwnerOrGroup, StringComparison.Ordinal)
        && string.Equals(connection.RepositoryName, address.RepositoryName, StringComparison.Ordinal);

    private static bool IsSlug(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Names(IEnumerable<string> names) => string.Join(", ", names.Distinct(StringComparer.Ordinal).Select(name => $"'{name}'"));

    /// <summary>The whole public address: the same owner and name exist on several hosts.</summary>
    private static string Address(GitConnection connection) => ExternalRepoUrlBuilder.Build(
        connection.ProviderType, connection.BaseUrl, connection.OwnerOrGroup, connection.RepositoryName, GitAuthType.HttpsToken);

    private static string ChooseSlug(PublicRepositoryAddress address, IEnumerable<GitInternalRepo> others)
    {
        var taken = others.Select(repo => repo.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var slug = ExternalRepoService.Slugify(address.RepositoryName);
        if (taken.Contains(slug)) slug = ExternalRepoService.Slugify($"{address.OwnerOrGroup}-{address.RepositoryName}");
        return taken.Contains(slug)
            ? throw new ConflictException($"This project already has a repository named '{slug}'.")
            : slug;
    }

    private async Task<ExternalRepoDto> ReadAsync(int projectId, CancellationToken ct) =>
        await externalRepos.GetForProjectAsync(projectId, ct).ConfigureAwait(false)
        ?? throw new NotFoundException($"Project {projectId} has no external repository.");
}
