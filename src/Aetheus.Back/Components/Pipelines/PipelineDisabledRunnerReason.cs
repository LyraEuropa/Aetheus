// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Makes "no online pipeline runner" actionable: when servers matching the stage exist but have their
/// pipeline-runner gate off, the reason names them and says who turned it off and how it comes back.
/// The reason keeps its original wording first, which the front and the stored-problem reader recognise.
/// </summary>
internal static class PipelineDisabledRunnerReason
{
    internal const int MaxNamedServers = 5;

    public static string Append(string reason, IReadOnlyCollection<DisabledRunnerCandidate> disabled)
    {
        if (disabled.Count == 0) return reason;
        var named = disabled.Take(MaxNamedServers).Select(Describe);
        var more = disabled.Count > MaxNamedServers ? $"; and {disabled.Count - MaxNamedServers} more" : string.Empty;
        return $"{reason} Servers matching this stage whose pipeline runner is disabled: {string.Join("; ", named)}{more}.";
    }

    private static string Describe(DisabledRunnerCandidate server) => server.AutoDisabled
        ? $"{server.Name} (disabled automatically: its agent reported it cannot run pipelines; its next eligible heartbeat turns it back on)"
        : $"{server.Name} (disabled by an administrator: enable the pipeline runner on the server page)";
}
