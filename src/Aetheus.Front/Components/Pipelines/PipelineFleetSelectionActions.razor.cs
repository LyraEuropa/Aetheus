// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>The actions on the rows picked in the fleet grid: update to the latest version of the template, or delete.
/// Each asks once for the whole selection and reports, per pipeline, what it did and why it left the others as they were.
/// The backend applies to each pipeline the rules of the single update and of the single delete.</summary>
public partial class PipelineFleetSelectionActions
{
    /// <summary>The names the delete confirmation lists; the rest is counted.</summary>
    internal const int NamesShown = 10;

    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private ListCacheService Cache { get; set; } = default!;
    [Inject] private PermissionService Permissions { get; set; } = default!;
    [Inject] private BusyVeil Veil { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The rows picked in the grid.</summary>
    [Parameter] public IReadOnlyList<PipelineFleetItemDto> Selected { get; set; } = [];

    /// <summary>Raised once an action ended, with what it did; the host reads the fleet again.</summary>
    [Parameter] public EventCallback<PipelineFleetSelectionReport> Completed { get; set; }

    private bool _running;

    internal async Task UpdateAsync()
    {
        if (_running) return;
        var lines = new List<string>();
        var eligible = new List<PipelineFleetItemDto>();
        foreach (var item in Selected)
        {
            if (UpdateSkipReason(item) is { } reason) lines.Add(Line(item.PipelineName, reason));
            else eligible.Add(item);
        }
        if (eligible.Count == 0)
        {
            await Completed.InvokeAsync(new PipelineFleetSelectionReport(
                OmniSeverity.Info, L["FleetSelectionUpdateNothing"].Value, lines));
            return;
        }
        var confirmed = await Dialog.Confirm(
            L["FleetSelectionUpdateConfirm", eligible.Count, lines.Count].Value, L["FleetSelectionUpdateTitle"].Value,
            new OmniConfirmOptions
            {
                OkButtonText = L["Update"].Value,
                CancelButtonText = L["GoBack"].Value,
                ConfirmIcon = OmniIconName.Download
            });
        if (confirmed != true) return;
        _running = true;
        try
        {
            var result = await Api.Pipelines.UpdateSelectedPipelinesAsync([.. eligible.Select(item => item.PipelineId)]);
            if (result is null)
            {
                Toast.Error("Error", "SaveFailed");
                return;
            }
            var updated = 0;
            foreach (var item in eligible)
            {
                var outcome = result.Items.FirstOrDefault(entry => entry.PipelineId == item.PipelineId);
                if (outcome is null)
                    lines.Add(Line(item.PipelineName, L["FleetSelectionSkipNotShipped"].Value));
                else if (outcome.Outcome == PipelineFleetBulkUpdateOutcome.Updated)
                    updated++;
                else
                    lines.Add(Line(item.PipelineName, Detail(L.Localize(outcome.Outcome), outcome.Reason)));
            }
            if (updated > 0) Toast.Success("Updated", "UpdateAllPipelinesResult", updated, lines.Count);
            await Completed.InvokeAsync(new PipelineFleetSelectionReport(
                lines.Count > 0 ? OmniSeverity.Warning : OmniSeverity.Success,
                L["UpdateAllPipelinesResult", updated, lines.Count].Value, lines));
        }
        catch (HttpRequestException)
        {
            Toast.Error("Error", "SaveFailed");
        }
        finally
        {
            _running = false;
        }
    }

    internal async Task DeleteAsync()
    {
        if (_running) return;
        var selected = Selected.ToList();
        var confirmed = await Dialog.Confirm(
            L["FleetSelectionDeleteConfirm", selected.Count, NamesText(selected)].Value, L["FleetSelectionDeleteTitle"].Value,
            new OmniConfirmOptions
            {
                Destructive = true,
                OkButtonText = L["Delete"].Value,
                CancelButtonText = L["GoBack"].Value
            });
        if (confirmed != true) return;
        // R-99: the page veil is held while the pipelines are deleted.
        await Veil.RunAsync(() => RunDeleteAsync(selected));
    }

    private async Task RunDeleteAsync(List<PipelineFleetItemDto> selected)
    {
        _running = true;
        try
        {
            var result = await Api.Pipelines.DeletePipelinesAsync([.. selected.Select(item => item.PipelineId)]);
            if (result is null)
            {
                Toast.Error("Error", "DeleteFailed");
                return;
            }
            var deleted = 0;
            var lines = new List<string>();
            foreach (var item in selected)
            {
                var outcome = result.Items.FirstOrDefault(entry => entry.PipelineId == item.PipelineId);
                if (outcome?.Outcome == PipelineBulkDeleteOutcome.Deleted)
                    deleted++;
                else
                    lines.Add(Line(item.PipelineName, Detail(
                        L.Localize(outcome?.Outcome ?? PipelineBulkDeleteOutcome.Skipped), outcome?.Reason)));
            }
            if (deleted > 0)
            {
                Cache.InvalidatePrefix("pipelines:");
                Toast.Success("Deleted", "FleetSelectionDeleteResult", deleted, lines.Count);
            }
            await Completed.InvokeAsync(new PipelineFleetSelectionReport(
                lines.Count > 0 ? OmniSeverity.Warning : OmniSeverity.Success,
                L["FleetSelectionDeleteResult", deleted, lines.Count].Value, lines));
        }
        catch (HttpRequestException)
        {
            Toast.Error("Error", "DeleteFailed");
        }
        finally
        {
            _running = false;
        }
    }

    /// <summary>Why a selected row cannot be updated, or null when it can: the update moves a pipeline to a newer
    /// version of the template it extends, and only one the caller may write.</summary>
    private string? UpdateSkipReason(PipelineFleetItemDto item) => item switch
    {
        { Freshness: PipelineFleetFreshness.Current } => L["FleetSelectionSkipCurrent"].Value,
        { Freshness: PipelineFleetFreshness.Outdated, LatestVersion: not null }
            when Permissions.CanWrite(ResourceType.Pipeline, item.PipelineId) => null,
        { Freshness: PipelineFleetFreshness.Outdated, LatestVersion: not null } => L["FleetSelectionSkipNoRight"].Value,
        _ => L["FleetSelectionSkipNoTemplate"].Value
    };

    /// <summary>The names the delete confirmation lists: the first <see cref="NamesShown"/>, the rest counted.</summary>
    internal string NamesText(IReadOnlyList<PipelineFleetItemDto> selected)
    {
        var shown = string.Join(", ", selected.Take(NamesShown).Select(item => item.PipelineName));
        return selected.Count > NamesShown
            ? $"{shown} {L["FleetSelectionAndMore", selected.Count - NamesShown].Value}"
            : shown;
    }

    private string Line(string pipelineName, string detail) => L["FleetSelectionLine", pipelineName, detail].Value;

    private static string Detail(string outcome, string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? outcome : $"{outcome}, {reason}";
}
