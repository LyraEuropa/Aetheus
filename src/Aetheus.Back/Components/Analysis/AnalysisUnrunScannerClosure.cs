// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines.Events;
using Aetheus.Back.Services.DomainEvents;

namespace Aetheus.Back.Components.Analysis;

/// <summary>
/// At the end of a successful run, closes the findings of the scanners the run's pipeline no longer runs
/// (<see cref="AnalysisUnrunScannerRepository"/>): the reports alone never close them, as a skipped or removed scanner
/// step publishes no report. Any other end of a run closes nothing, a Success whose result is refused included.
/// </summary>
internal sealed class AnalysisUnrunScannerClosure(
    AnalysisUnrunScannerRepository repository,
    TimeProvider timeProvider,
    ILogger<AnalysisUnrunScannerClosure> logger) : IDomainEventHandler<PipelineRunCompletedEvent>
{
    public async Task HandleAsync(PipelineRunCompletedEvent domainEvent, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        if (domainEvent.Outcome != PipelineStatus.Success) return;
        var closed = await repository.CloseFindingsOfScannersNoLongerRunAsync(
            domainEvent.PipelineRunId, domainEvent.Scope, timeProvider.GetUtcNow().UtcDateTime, ct).ConfigureAwait(false);
        if (closed > 0)
            logger.LogInformation(
                "Run {RunId} closed {Count} analysis findings whose scanner its pipeline no longer runs",
                domainEvent.PipelineRunId, closed);
    }
}
