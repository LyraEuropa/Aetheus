// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Components.Pipelines;

/// <summary>R-8: "Update all pipelines" of a project, or of the fleet when <see cref="ProjectId"/> is null.</summary>
public partial class PipelineTemplatesBulkUpdate
{
    [Inject] private ApiClient Api { get; set; } = default!;
    [Inject] private OmniDialogService Dialog { get; set; } = default!;
    [Inject] private NotifyHelper Toast { get; set; } = default!;
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The project whose pipelines move; null moves the caller's whole fleet.</summary>
    [Parameter] public int? ProjectId { get; set; }

    /// <summary>Whether the button shows: the host knows a pipeline has a newer version and the caller may write.</summary>
    [Parameter] public bool Visible { get; set; }

    /// <summary>Raised once pipelines moved, so the host reads them again.</summary>
    [Parameter] public EventCallback Updated { get; set; }

    /// <summary>R-27: the pipelines of the scope pinned on an older version of their template, named in a warning
    /// whether or not the caller may update them. Empty shows no warning.</summary>
    [Parameter] public IReadOnlyList<PipelineFleetItemDto> OutdatedPipelines { get; set; } = [];

    // A project with many old pipelines names the first ones and counts the rest, so the warning stays short.
    private const int MaxListedOutdated = 10;

    // The result of an update replaces the warning: it names what stayed as it was, and the host reloads the list.
    private bool ShowsOutdatedWarning => OutdatedPipelines.Count > 0 && _result is null;

    // D18-23b: the pipelines named by the warning go in small requests: one request for the whole scope runs as long as the
    // sum of the updates (each commits to the project's Git repository), and a browser that stops waiting (the HTTP client
    // gives up after 100 seconds) used to end the click in silence while the server went on or stopped midway.
    private const int ChunkSize = 2;

    private PipelineFleetBulkUpdateResultDto? _result;
    private bool _running;
    private int _done;
    private int _total;

    /// <summary>Why the update stopped before the end; null when it ran to its end. Persistent, unlike a toast.</summary>
    private string? _failure;

    private List<PipelineFleetBulkUpdateItemDto> NotUpdated =>
        _result?.Items.Where(item => item.Outcome != PipelineFleetBulkUpdateOutcome.Updated).ToList() ?? [];

    private int UpdatedCount =>
        _result?.Items.Count(item => item.Outcome == PipelineFleetBulkUpdateOutcome.Updated) ?? 0;

    private OmniSeverity ResultSeverity => NotUpdated.Count > 0
        ? OmniSeverity.Warning
        : UpdatedCount > 0 ? OmniSeverity.Success : OmniSeverity.Info;

    private string? ResultTitle => _result is { Items.Count: > 0 }
        ? L["UpdateAllPipelinesResult", UpdatedCount, NotUpdated.Count].Value
        : null;

    internal async Task RunAsync()
    {
        if (_running) return;
        // The single update confirms on its preview page: the batch asks once, for every pipeline.
        var confirmed = await Dialog.Confirm(L["UpdateAllPipelinesConfirm"].Value, L["UpdateAllPipelines"].Value,
            new OmniConfirmOptions
            {
                OkButtonText = L["UpdateAllPipelinesShort"].Value,
                CancelButtonText = L["GoBack"].Value,
                ConfirmIcon = OmniIconName.Download
            });
        if (confirmed != true) return;
        await ApplyAsync();
    }

    /// <summary>Moves the pipelines of the scope in small requests and reports the outcome: this method owns the
    /// success notification of the mutation, the persistent failure text and the host reload.</summary>
    private async Task ApplyAsync()
    {
        _running = true;
        _failure = null;
        _result = null;
        var items = new List<PipelineFleetBulkUpdateItemDto>();
        try
        {
            var ids = OutdatedPipelines.Select(item => item.PipelineId).Distinct().ToList();
            _done = 0;
            _total = ids.Count;
            if (ids.Count == 0)
                items.AddRange(await Read(await Api.Pipelines.UpdateAllGenericTemplatePipelinesAsync(ProjectId)));
            foreach (var chunk in ids.Chunk(ChunkSize))
            {
                items.AddRange(await Read(await Api.Pipelines.UpdateSelectedPipelinesAsync(chunk)));
                _done += chunk.Length;
                StateHasChanged();
            }
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException
            or System.Text.Json.JsonException or NotSupportedException)
        {
            // Mandatory: every way the call can end without an answer (no connection, a timeout, a body that is not
            // the result) is shown, with what moved before it, never swallowed (D18-23b).
            _failure = FailureText(exception);
            Toast.Error("Error", "UpdateAllPipelinesFailed", _failure);
        }
        finally
        {
            _running = false;
        }
        _result = new PipelineFleetBulkUpdateResultDto { Items = items };
        if (UpdatedCount > 0)
            Toast.Success("Updated", "UpdateAllPipelinesResult", UpdatedCount, NotUpdated.Count);
        // The server may have moved pipelines before a failure: the host reads them again whenever something moved or broke.
        if (UpdatedCount > 0 || _failure is not null)
            await Updated.InvokeAsync();
    }
    // A refusal of the request itself (a null answer: status 4xx or 5xx) stops the run like any other failure.
    private Task<List<PipelineFleetBulkUpdateItemDto>> Read(PipelineFleetBulkUpdateResultDto? answer) =>
        answer is null
            ? throw new HttpRequestException(L["SaveFailed"].Value)
            : Task.FromResult(answer.Items);

    private string FailureText(Exception exception) =>
        exception is TaskCanceledException { InnerException: TimeoutException }
            ? L["UpdateAllPipelinesTimeout"].Value
            : exception.Message;

    private void DismissResult()
    {
        _result = null;
        _failure = null;
    }

    private string ItemText(PipelineFleetBulkUpdateItemDto item)
    {
        var outcome = L.Localize(item.Outcome);
        var detail = ExplainsItself(item.Outcome) || string.IsNullOrWhiteSpace(item.Reason) ? outcome : $"{outcome}, {item.Reason}";
        return L["UpdateAllPipelinesItem", item.PipelineName, item.TemplateName, item.FromVersion, item.ToVersion, detail].Value;
    }

    /// <summary>The outcomes of a pipeline the update leaves alone are explained in full by their localized text; the server's
    /// reason is English and would only repeat it. The other refusals carry the server's own reason.</summary>
    internal static bool ExplainsItself(PipelineFleetBulkUpdateOutcome outcome) => outcome is PipelineFleetBulkUpdateOutcome.ReadOnlyImport
        or PipelineFleetBulkUpdateOutcome.OrganizationTemplate or PipelineFleetBulkUpdateOutcome.NoOrganization;
}
