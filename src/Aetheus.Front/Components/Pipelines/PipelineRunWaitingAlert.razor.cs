// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// Why the run on screen is not advancing. Its own component so the run page stays within the
/// file-size budget (FileSizeAuditTests); the aggregation across triggered children lives in
/// <see cref="PipelineRunWaitingSummary"/>.
/// </summary>
public partial class PipelineRunWaitingAlert
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter] public IReadOnlyList<PipelineRunWaitingSummary.WaitView> Waits { get; set; } = [];

    /// <summary>The scheduler's sentence, in the reader's language when the page knows it (the wait for memory on
    /// an agent, the wait for a place on a server); any other reason is shown as recorded.</summary>
    internal string Describe(string reason)
    {
        if (AgentMemoryWait.TryParse(reason, out var server, out var thresholdMiB))
            return string.Format(CultureInfo.CurrentCulture, L["RunWaitingAgentMemory"].Value, server, thresholdMiB);
        if (PipelineRunPlaceWait.TryParseLimit(reason, out server, out var limit))
            return string.Format(CultureInfo.CurrentCulture, L["RunWaitingServerPlace"].Value, server, limit);
        return PipelineRunPlaceWait.TryParseDeployment(reason, out server, out var pipeline, out var number)
            ? string.Format(CultureInfo.CurrentCulture, L["RunWaitingServerDeployment"].Value, server, pipeline, number)
            : reason;
    }
}
