// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Pipelines;

/// <summary>The <see cref="Aetheus.Shared.Components.Shared.ApiError.Code"/> of a refused pipeline operation.</summary>
public static class PipelineErrorCodes
{
    /// <summary>A29-7: a validation pipeline is not deleted while packages it published still have their artifacts and the
    /// project has a candidate.</summary>
    public const string PackagesStillKept = "PipelinePackagesStillKept";
}
