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
    /// an agent); any other reason is shown as recorded.</summary>
    internal string Describe(string reason) =>
        AgentMemoryWait.TryParse(reason, out var server, out var thresholdMiB)
            ? string.Format(CultureInfo.CurrentCulture, L["RunWaitingAgentMemory"].Value, server, thresholdMiB)
            : reason;
}
