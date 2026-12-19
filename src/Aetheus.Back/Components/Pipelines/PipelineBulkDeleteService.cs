// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

public interface IPipelineBulkDeleteService
{
    /// <summary>Deletes the pipelines one by one through the single delete (<see cref="IPipelineService.DeletePipelineAsync"/>).
    /// <paramref name="canDelete"/> is the authorization of that single delete, asked for each pipeline first; a pipeline
    /// refused or already gone is reported and does not stop the others.</summary>
    Task<PipelineBulkDeleteResultDto> DeleteAsync(
        IReadOnlyCollection<int> pipelineIds,
        Func<int, CancellationToken, Task<bool>> canDelete,
        CancellationToken ct = default);
}

/// <summary>
/// Each delete is the one a user runs by hand on the pipeline page: the definition is removed from the pipeline's own
/// repository, then the pipeline from the database, and the delete is audited. What that path refuses (a repository
/// that cannot be updated) leaves the pipeline as it is and is reported for it. An unexpected failure stops the batch:
/// the pipeline that failed is reported refused without the failure's text, and the ones not tried are reported skipped.
/// </summary>
internal sealed class PipelineBulkDeleteService(
    IPipelineService pipelineService,
    ILogger<PipelineBulkDeleteService> logger) : IPipelineBulkDeleteService
{
    public async Task<PipelineBulkDeleteResultDto> DeleteAsync(
        IReadOnlyCollection<int> pipelineIds,
        Func<int, CancellationToken, Task<bool>> canDelete,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pipelineIds);
        ArgumentNullException.ThrowIfNull(canDelete);
        var items = new List<PipelineBulkDeleteItemDto>(pipelineIds.Count);
        var stopped = false;
        foreach (var id in pipelineIds.Distinct())
        {
            if (stopped)
            {
                items.Add(Item(id, PipelineBulkDeleteOutcome.Skipped));
                continue;
            }
            if (!await canDelete(id, ct).ConfigureAwait(false))
            {
                items.Add(Item(id, PipelineBulkDeleteOutcome.Forbidden));
                continue;
            }
            var (item, unexpected) = await DeleteOneAsync(id, ct).ConfigureAwait(false);
            items.Add(item);
            stopped = unexpected;
        }
        return new PipelineBulkDeleteResultDto { Items = items };
    }

    private async Task<(PipelineBulkDeleteItemDto Item, bool Unexpected)> DeleteOneAsync(int id, CancellationToken ct)
    {
        try
        {
            var deleted = await pipelineService.DeletePipelineAsync(id, ct).ConfigureAwait(false);
            return (Item(id, deleted ? PipelineBulkDeleteOutcome.Deleted : PipelineBulkDeleteOutcome.NotFound), false);
        }
        catch (Exception exception) when (exception is ConflictException or BadRequestException or NotFoundException)
        {
            // Mandatory: the delete path refuses with exceptions (409 when the repository cannot be updated); the
            // pipelines before this one are already gone, so one refusal must not stop the others nor turn the whole
            // batch into an error: the caller reads it in the result, for this pipeline.
            logger.LogWarning("Pipeline {PipelineId} stays: its deletion was refused: {Reason}", id, exception.Message);
            return (Item(id, PipelineBulkDeleteOutcome.Refused, exception.Message), false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Mandatory: the pipelines before this one are already gone, so the caller must still read what happened to
            // each. The failure's text stays in the log, never in the answer; the batch stops because the shared
            // database context may still track the pipeline that failed.
            logger.LogError(exception, "Pipeline {PipelineId}: the deletion failed unexpectedly, the batch stops", id);
            return (Item(id, PipelineBulkDeleteOutcome.Refused, "unexpected error, see the server log"), true);
        }
    }

    private static PipelineBulkDeleteItemDto Item(int id, PipelineBulkDeleteOutcome outcome, string? reason = null) =>
        new() { PipelineId = id, Outcome = outcome, Reason = reason };
}
