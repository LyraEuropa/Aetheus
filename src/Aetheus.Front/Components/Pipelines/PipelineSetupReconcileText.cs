// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Pipelines;

/// <summary>The sentences the summary and the end of the wizard say about the kept pipelines they bring in line with the choices:
/// which one is updated and how, which one is already in line, which one is kept as it is and why.</summary>
internal static class PipelineSetupReconcileText
{
    public static string Sentence(IStringLocalizer<AppStrings> localizer, PipelineSetupReconcileItemDto item)
    {
        ArgumentNullException.ThrowIfNull(localizer);
        ArgumentNullException.ThrowIfNull(item);
        return item.Outcome switch
        {
            PipelineSetupReconcileOutcome.Updated =>
                string.Format(localizer["PipelineSetupReconcileUpdated"].Value, item.PipelineName, Changes(localizer, item)),
            PipelineSetupReconcileOutcome.Unchanged =>
                string.Format(localizer["PipelineSetupReconcileUnchanged"].Value, item.PipelineName),
            _ => string.Format(localizer["PipelineSetupReconcileSkipped"].Value, item.PipelineName, Reason(localizer, item))
        };
    }

    /// <summary>The changes in the order they are written: the variables as written in the pipeline, then the chain.</summary>
    public static string Changes(IStringLocalizer<AppStrings> localizer, PipelineSetupReconcileItemDto item) =>
        string.Join(", ", item.Changes.Select(change => change.Kind switch
        {
            PipelineSetupReconcileChangeKind.AddOnSuccess => string.Format(localizer["PipelineSetupReconcileChain"].Value, change.Name),
            // R-24: the server choice of an older deployment or fast release, and where the server is recorded instead.
            PipelineSetupReconcileChangeKind.RemoveServerChoice =>
                string.Format(localizer["PipelineSetupReconcileServerChoiceRemoved"].Value, change.Name),
            PipelineSetupReconcileChangeKind.RecordServer =>
                string.Format(localizer["PipelineSetupReconcileServerRecorded"].Value, change.Value, change.Name),
            PipelineSetupReconcileChangeKind.KeepRecordedServer =>
                string.Format(localizer["PipelineSetupReconcileServerKept"].Value, change.Name, change.Value),
            _ => $"{change.Name} = {change.Value}"
        }));

    private static string Reason(IStringLocalizer<AppStrings> localizer, PipelineSetupReconcileItemDto item) => item.SkipReason switch
    {
        PipelineSetupReconcileSkipReason.OtherTemplate => localizer["PipelineSetupReconcileReasonOtherTemplate"].Value,
        PipelineSetupReconcileSkipReason.UnsupportedLayout =>
            string.Format(localizer["PipelineSetupReconcileReasonLayout"].Value, item.Detail),
        PipelineSetupReconcileSkipReason.Refused =>
            string.Format(localizer["PipelineSetupReconcileReasonRefused"].Value, item.Detail),
        PipelineSetupReconcileSkipReason.Forbidden => localizer["PipelineSetupReconcileReasonForbidden"].Value,
        PipelineSetupReconcileSkipReason.NoProductionLibrary =>
            string.Format(localizer["PipelineSetupReconcileReasonNoProductionLibrary"].Value, item.Detail),
        _ => localizer["PipelineSetupReconcileReasonNotFound"].Value
    };
}
