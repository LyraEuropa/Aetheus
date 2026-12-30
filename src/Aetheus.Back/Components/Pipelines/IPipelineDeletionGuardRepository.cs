// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>What deleting a pipeline would break.</summary>
public interface IPipelineDeletionGuardRepository
{
    /// <summary>A29-7: the versions of the packages that deleting this pipeline would let <c>latest</c> or a rollback put online,
    /// newest first. Only for a validation umbrella beside a candidate: the releases it published whose payload is on the run of
    /// another pipeline (the CI of the template), which stays when the validation and the trace of the publisher go.</summary>
    Task<List<string>> GetPackageVersionsLeftDeployableAsync(int pipelineId, int? projectId, CancellationToken ct = default);
}
