// SPDX-License-Identifier: EUPL-1.2
using System.Net;

namespace Aetheus.Front.Components.Pipelines;

/// <summary>
/// "Lancer après..." (recette R-40): makes <see cref="Item"/> start after another pipeline of its organization. The pipelines
/// offered are the ones the fleet lists for the reader (those they may read) in <see cref="OrganizationId"/>, without the
/// pipeline itself; the backend checks the organization and the read right again and refuses anything else with one answer.
/// The dialog does the write itself and says a refusal in place, like the schedule dialog.
/// </summary>
public partial class PipelineScheduleAfterDialog
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;
    [Inject] private BusyVeil Veil { get; set; } = default!;
    [Inject] private NotifyHelper Notify { get; set; } = default!;

    /// <summary>The pipeline that is to start after another one.</summary>
    [Parameter, EditorRequired] public ScheduledTaskDto Item { get; set; } = default!;

    /// <summary>The organization of <see cref="Item"/>: only its pipelines are offered.</summary>
    [Parameter] public int OrganizationId { get; set; }

    private readonly EditModel _model = new();
    private IReadOnlyList<OmniOption<int?>> _upstreamOptions = [];
    private IReadOnlyList<OmniOption<string>> _whenOptions = [];
    private (HttpStatusCode Status, string? Message)? _refusal;
    private bool _loading;
    private bool _loadFailed;
    private bool _busy;

    protected override async Task OnInitializedAsync()
    {
        _whenOptions =
        [
            new(PipelineAfterTriggers.WhenCompleted, L["ScheduleAfterWhenCompleted"].Value),
            new(PipelineAfterTriggers.WhenSuccess, L["ScheduleAfterWhenSuccess"].Value)
        ];
        _model.UpstreamPipelineId = Item.AfterPipelineId;
        _model.When = Item.AfterSuccessOnly ? PipelineAfterTriggers.WhenSuccess : PipelineAfterTriggers.WhenCompleted;

        _loading = true;
        try
        {
            var candidates = await ReadCandidatesAsync();
            _upstreamOptions = [.. candidates.Select(candidate => new OmniOption<int?>(candidate.PipelineId, LabelOf(candidate)))];
        }
        catch (HttpRequestException)
        {
            _loadFailed = true;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>"owner / pipeline": two projects may have pipelines of the same name.</summary>
    private static string LabelOf(PipelineFleetItemDto item) =>
        string.IsNullOrWhiteSpace(item.OwnerName) ? item.PipelineName : $"{item.OwnerName} / {item.PipelineName}";

    /// <summary>The pipelines of the organization the reader may read, without this one. The fleet lists them page by page.</summary>
    private async Task<List<PipelineFleetItemDto>> ReadCandidatesAsync()
    {
        var all = new List<PipelineFleetItemDto>();
        for (var page = 1; page <= 50; page++)
        {
            var result = await Api.Pipelines.GetPipelineFleetAsync(page, 100);
            all.AddRange(result.Items);
            if (result.Items.Count == 0 || all.Count >= result.TotalCount) break;
        }

        return [.. all
            .Where(item => item.OrganizationId == OrganizationId && item.PipelineId != Item.PipelineId)
            .OrderBy(LabelOf, StringComparer.CurrentCultureIgnoreCase)];
    }

    private async Task SaveAsync()
    {
        if (_model.UpstreamPipelineId is not { } upstreamId) return;
        var request = new UpdatePipelineAfterRequest
        {
            UpstreamPipelineId = upstreamId,
            When = _model.When,
            ExpectedCronExpression = Item.CronExpression,
            // A chained pipeline is drawn as running but is not scheduled for the engine.
            ExpectedEnabled = Item is { AfterPipelineName: null, Enabled: true }
        };

        _busy = true;
        _refusal = null;
        ScheduleWrite.Outcome outcome;
        try
        {
            outcome = await ScheduleWrite.RunAsync(
                Veil, L, () => Api.PipelineSchedules.UpdateAfterAsync(Item.PipelineId, request));
        }
        finally
        {
            _busy = false;
        }

        _refusal = outcome.Refusal;
        if (outcome.Pipeline is not { } pipeline) return;
        var upstream = _upstreamOptions.FirstOrDefault(option => option.Value == upstreamId)?.Text ?? string.Empty;
        Notify.Notify(OmniSeverity.Success, "ScheduleSaved", string.Format(L["ScheduleAfterSavedDetail"].Value, pipeline.Name, upstream));
        if (pipeline.OwnerInactive)
            Notify.Warning("PipelineOwnerInactive", "PipelineOwnerInactiveHint", pipeline.OwnerUsername ?? L["PipelineOwnerMissing"].Value);
        Dialog.Close(new PipelineScheduleDialogResult(Saved: true, Reload: false, Item.PipelineId, pipeline.Name));
    }

    private void CloseForReload() => Dialog.Close(new PipelineScheduleDialogResult(Saved: false, Reload: true));

    private void Cancel() => Dialog.Close(null);

    private sealed class EditModel
    {
        [Required]
        public int? UpstreamPipelineId { get; set; }

        public string When { get; set; } = PipelineAfterTriggers.WhenCompleted;
    }
}
