// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Services;

public sealed class SecretMaskingRepository(AppDbContext db) : ISecretMaskingRepository
{
    public async Task<int?> GetPipelineIdForRunAsync(int pipelineRunId, CancellationToken ct = default)
    {
        return await db.PipelineRuns
            .AsNoTracking()
            .Where(r => r.Id == pipelineRunId)
            .Select(r => (int?)r.PipelineId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<(string? YamlDefinition, int? ProjectId)> GetPipelineYamlAndProjectAsync(int pipelineId, CancellationToken ct = default)
    {
        var result = await db.Pipelines
            .AsNoTracking()
            .Where(p => p.Id == pipelineId)
            .Select(p => new { p.YamlDefinition, p.ProjectId, p.EnvironmentId, p.ProjectServerId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (result is null) return (null, null);

        // Same precedence as the run's variable resolution (the pipeline's own project, else the one of
        // the environment or project server that owns it): the vaults masked are the vaults resolved.
        var projectId = result.ProjectId;
        if (projectId is null && result.EnvironmentId is { } environmentId)
            projectId = await db.Environments.AsNoTracking()
                .Where(e => e.Id == environmentId)
                .Select(e => e.ProjectId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        else if (projectId is null && result.ProjectServerId is { } projectServerId)
            projectId = await db.ProjectServers.AsNoTracking()
                .Where(ps => ps.Id == projectServerId)
                .Select(ps => (int?)ps.ProjectId)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

        return (result.YamlDefinition, projectId);
    }

    public async Task<string?> GetRunYamlSnapshotAsync(int pipelineRunId, CancellationToken ct = default)
    {
        return await db.PipelineRuns
            .AsNoTracking()
            .Where(r => r.Id == pipelineRunId)
            .Select(r => r.YamlSnapshot)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<List<string>> GetEncryptedSecretsAsync(List<string> vaultNames, int? projectId, CancellationToken ct = default)
    {
        return await db.VaultSecrets
            .AsNoTracking()
            .Where(vs => vaultNames.Contains(vs.Vault.Name)
                && (vs.Vault.ProjectId == projectId || vs.Vault.ProjectId == null))
            .Select(vs => vs.EncryptedValue)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }
}
