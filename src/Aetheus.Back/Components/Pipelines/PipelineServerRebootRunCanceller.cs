// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Servers;

namespace Aetheus.Back.Components.Pipelines;

/// <inheritdoc cref="IServerRebootRunCanceller"/>
internal sealed class PipelineServerRebootRunCanceller(IPipelineRunService runs) : IServerRebootRunCanceller
{
    public Task<bool> CancelAsync(int runId, string reason, CancellationToken ct) =>
        runs.CancelRunAsync(runId, PipelineRunCancellation.BySystem(reason), ct);
}
