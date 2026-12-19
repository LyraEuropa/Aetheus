// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>Deletes the pipelines selected in the fleet grid, each one under the rule of the single delete.</summary>
public sealed record PipelineBulkDeleteRequest
{
    public const int MaxPipelines = 200;

    [Required, MinLength(1), MaxLength(MaxPipelines)]
    public List<int> PipelineIds { get; init; } = [];
}

/// <summary>What the bulk delete did with one pipeline.</summary>
public enum PipelineBulkDeleteOutcome
{
    Deleted,
    /// <summary>The caller may not delete this pipeline (Admin on it is required): unchanged.</summary>
    Forbidden,
    /// <summary>The pipeline was already gone.</summary>
    NotFound,
    /// <summary>The delete path refused it (for example its repository could not be updated): unchanged.</summary>
    Refused,
    /// <summary>Not tried: an unexpected failure stopped the batch before this pipeline.</summary>
    Skipped
}

public sealed record PipelineBulkDeleteItemDto
{
    public int PipelineId { get; init; }
    public PipelineBulkDeleteOutcome Outcome { get; init; }
    /// <summary>Why a refused pipeline stayed as it is, as the delete path gave it.</summary>
    public string? Reason { get; init; }
}

public sealed record PipelineBulkDeleteResultDto
{
    public List<PipelineBulkDeleteItemDto> Items { get; init; } = [];
}
