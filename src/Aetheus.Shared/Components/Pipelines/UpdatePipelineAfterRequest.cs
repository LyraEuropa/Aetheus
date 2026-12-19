// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;

namespace Aetheus.Shared.Components.Pipelines;

/// <summary>
/// Recette R-40, the body of <c>PUT api/pipelines/{id}/after</c>: the pipeline starts after
/// <see cref="UpstreamPipelineId"/> (a pipeline of the same organization the caller may read) instead of at a fixed time.
/// Its YAML gets <c>trigger: after</c> and an <c>after:</c> block, and loses its <c>schedule:</c>. The two <c>Expected</c>
/// fields are what the caller last read (<see cref="ScheduledTaskDto.CronExpression"/>, and whether the engine fired a
/// schedule): when the pipeline no longer says that, the write is refused (409).
/// </summary>
public sealed record UpdatePipelineAfterRequest
{
    /// <summary>The pipeline to start after.</summary>
    [Range(1, int.MaxValue)]
    public int UpstreamPipelineId { get; init; }

    /// <summary><see cref="PipelineAfterTriggers.WhenCompleted"/> or <see cref="PipelineAfterTriggers.WhenSuccess"/>.</summary>
    [Required]
    [StringLength(20)]
    public string When { get; init; } = PipelineAfterTriggers.WhenCompleted;

    /// <summary>The schedule expression the caller read; null or empty when the pipeline had none.</summary>
    [StringLength(255)]
    public string? ExpectedCronExpression { get; init; }

    /// <summary>Whether the caller read the schedule as fired by the engine (<c>trigger: schedule</c>).</summary>
    public bool ExpectedEnabled { get; init; }
}
