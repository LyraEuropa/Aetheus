// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Services;

public interface ISecretMaskingRepository
{
    Task<int?> GetPipelineIdForRunAsync(int pipelineRunId, CancellationToken ct = default);

    /// <summary>The pipeline's stored definition and the project its vaults resolve against: its own, or the
    /// one of the environment or project server that owns it, as the run's variable resolution reads it.</summary>
    Task<(string? YamlDefinition, int? ProjectId)> GetPipelineYamlAndProjectAsync(int pipelineId, CancellationToken ct = default);

    /// <summary>The definition the run executes (captured at launch, templates resolved); null or blank for a
    /// run that has none.</summary>
    Task<string?> GetRunYamlSnapshotAsync(int pipelineRunId, CancellationToken ct = default);

    Task<List<string>> GetEncryptedSecretsAsync(List<string> vaultNames, int? projectId, CancellationToken ct = default);
}
