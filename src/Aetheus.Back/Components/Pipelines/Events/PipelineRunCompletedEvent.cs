// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Pipelines.Events;

/// <param name="PipelineRunId">The run that ended.</param>
/// <param name="Status">The status the run was asked to end with.</param>
/// <param name="Scope">What the raiser already held about the run (its pipeline, project and branch), so a handler
/// that needs only that does not read it again on the completion path; null when the raiser did not load the run,
/// and the handler then reads it itself.</param>
public sealed record PipelineRunCompletedEvent(int PipelineRunId, PipelineStatus Status, CompletedRunScope? Scope = null)
    : IDomainEvent;

/// <summary>The pipeline, project and branch of a completed run, as loaded by whoever completed it.</summary>
/// <param name="ProjectOrganizationId">The organization of the run's project when the raiser loaded the project with the
/// pipeline; null when it did not (a handler that needs it then reads it).</param>
public sealed record CompletedRunScope(int PipelineId, int? ProjectId, string? BranchName, int? ProjectOrganizationId = null)
{
    /// <summary>The scope of a run loaded with its pipeline (and, when included, the pipeline's project).</summary>
    public static CompletedRunScope Of(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(run.Pipeline);
        return new CompletedRunScope(run.PipelineId, run.Pipeline.ProjectId, run.BranchName, run.Pipeline.Project?.OrganizationId);
    }
}
