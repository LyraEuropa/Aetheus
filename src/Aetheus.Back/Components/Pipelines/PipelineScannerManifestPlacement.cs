// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// The placement half of the candidate scanner manifest rule. The launch preflight
/// (<see cref="PipelineScannerManifestPreflight"/>) admits a candidate when at least one runner its scanner stages may
/// use reports the scanner manifest this backend embeds, and <see cref="PipelineScannerTaskFactory"/> refuses a scanner
/// task on any runner that does not. Between the two, the placement must therefore choose such a runner when one is
/// online: since ADR-062 the agent ships on its own series, so a fleet can mix an agent built before a manifest change
/// with one built after it, and a choice by load alone handed the scanners of candidate run 5303 (2026-12-16) to the
/// newer Windows agent while the Linux one reported the expected manifest.
///
/// The rule changes no check: the task factory still refuses a runner that does not report the exact manifest. It
/// only narrows the choice, within the same selector, organization, OS, capability, Docker and shell rules
/// (<see cref="IPipelineRunnerTargetReader.FindOnlineRunnerAmongAsync"/>). When no runner reporting the manifest is
/// online the first choice stays, and the scanner step fails with the factory's readable refusal as before.
/// </summary>
internal static class PipelineScannerManifestPlacement
{
    /// <summary>True when the run's scanners must run on an agent reporting the backend's embedded manifest (a run
    /// triggered by the self-deploy candidate or by a pipeline extending the shipped candidate template).</summary>
    public static bool RequiresBackendManifest(IReadOnlyDictionary<string, string> variables) =>
        PipelineScannerTaskFactory.RequiresCandidateScannerManifest(
            variables.GetValueOrDefault("UPSTREAM_PIPELINE"),
            variables.GetValueOrDefault(PipelineScannerTaskFactory.UpstreamTemplateVariable));

    /// <summary>True when the agent's last report carries the scanner manifest this backend embeds.</summary>
    public static bool ReportsBackendManifest(string? scannerCapabilitiesJson) =>
        string.Equals(
            TaskRepository.ExtractScannerManifestSha256(scannerCapabilitiesJson),
            ScannerManifestCatalog.Sha256,
            StringComparison.Ordinal);

    /// <summary>
    /// The runner for work whose scanners need the backend manifest, and the candidates any later replacement (the
    /// reboot-window placement) must stay within: <paramref name="chosen"/> when it reports the manifest, else the
    /// least busy online candidate that does, else <paramref name="chosen"/>. The candidates come back narrowed to the
    /// runners reporting the manifest when the returned runner is one of them, unchanged otherwise.
    /// </summary>
    public static async Task<(Server Server, IReadOnlyCollection<int> Candidates)> PlaceAsync(
        IPipelineRunnerTargetReader repo, Server chosen, IReadOnlyCollection<int> candidates, RunnerPlacementNeeds needs,
        CancellationToken ct)
    {
        if (candidates.Count == 0) return (chosen, candidates);
        var facts = await repo.GetRunnerFactsAsync(candidates, ct).ConfigureAwait(false);
        var compatible = facts
            .Where(runner => ReportsBackendManifest(runner.ScannerCapabilitiesJson))
            .Select(runner => runner.Id)
            .ToList();
        if (compatible.Count == 0) return (chosen, candidates);
        var server = ReportsBackendManifest(chosen.ScannerCapabilitiesJson)
            ? chosen
            : await repo.FindOnlineRunnerAmongAsync(compatible, needs, ct).ConfigureAwait(false) ?? chosen;
        return compatible.Contains(server.Id) ? (server, compatible) : (server, candidates);
    }
}
