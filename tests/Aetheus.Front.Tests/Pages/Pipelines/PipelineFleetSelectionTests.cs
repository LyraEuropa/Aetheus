// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages;

/// <summary>The rows picked in the pipeline list can be updated to their template's latest version or deleted: the actions
/// show once a row is picked, each asks once, sends the picked pipelines only and reports what happened to each.</summary>
public sealed class PipelineFleetSelectionTests : BunitContext
{
    private const string UpdateUrl = "api/pipelines/fleet-update/generic-templates";
    private const string DeleteUrl = "api/pipelines/bulk-delete";
    private readonly BunitTestHelper.TestHandler _handler;

    public PipelineFleetSelectionTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        BunitTestHelper.UseImmediateDialogs(this);
    }

    private ImmediateDialogService Dialog => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();

    private static PipelineFleetItemDto Row(int id, string name, PipelineFleetFreshness freshness, int? latest = 2) => new()
    {
        PipelineId = id,
        PipelineName = name,
        TemplateName = "ci",
        PinnedVersion = 1,
        LatestVersion = latest,
        Freshness = freshness
    };

    private IRenderedComponent<PipelineFleetSelectionActions> RenderActions(
        IReadOnlyList<PipelineFleetItemDto> selected, Action<PipelineFleetSelectionReport> completed) =>
        Render<PipelineFleetSelectionActions>(parameters => parameters
            .Add(component => component.Selected, selected)
            .Add(component => component.Completed, completed));

    [Fact]
    public void TheActionsHoldOneMainActionAndDeleteInTheMenu()
    {
        var cut = RenderActions([Row(1, "a", PipelineFleetFreshness.Outdated)], _ => { });

        var split = cut.FindComponent<OmniSplitButton>();
        Assert.Equal(OmniButtonVariant.Primary, split.Instance.Variant);
        Assert.Equal("FleetSelectionUpdate", split.Instance.Text);
        // The menu draws its entries once opened.
        cut.Find("button.omni-split-button__toggle").Click();
        var deleteItem = cut.FindComponent<OmniMenuItem>();
        Assert.Equal(OmniTone.Danger, deleteItem.Instance.Tone);
        Assert.Single(cut.FindComponents<OmniMenuItem>());
    }

    [Fact]
    public async Task Update_SendsOnlyThePipelinesThatCanMove_AndReportsTheOthersWithTheirReason()
    {
        _handler.SetJsonResponse(HttpMethod.Post, UpdateUrl, new PipelineFleetBulkUpdateResultDto
        {
            Items = [new PipelineFleetBulkUpdateItemDto { PipelineId = 2, PipelineName = "b", Outcome = PipelineFleetBulkUpdateOutcome.Updated }]
        });
        Dialog.ConfirmResult = true;
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions(
            [Row(1, "a", PipelineFleetFreshness.Current), Row(2, "b", PipelineFleetFreshness.Outdated), Row(3, "c", PipelineFleetFreshness.OffCatalog, latest: null)],
            result => report = result);

        await cut.InvokeAsync(cut.Instance.UpdateAsync);

        var request = Assert.Single(_handler.RequestDetails, item => item.Method == "POST");
        Assert.Contains("\"pipelineIds\":[2]", request.Body, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(report);
        Assert.Equal(OmniSeverity.Warning, report.Severity);
        Assert.Equal(2, report.Lines.Count);
    }

    [Fact]
    public async Task Update_APipelineTheBackendLeftOutOrRefused_IsReportedNotCountedAsUpdated()
    {
        _handler.SetJsonResponse(HttpMethod.Post, UpdateUrl, new PipelineFleetBulkUpdateResultDto
        {
            Items = [new PipelineFleetBulkUpdateItemDto { PipelineId = 2, PipelineName = "b", Outcome = PipelineFleetBulkUpdateOutcome.Refused, Reason = "changed in the repository" }]
        });
        Dialog.ConfirmResult = true;
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions(
            [Row(2, "b", PipelineFleetFreshness.Outdated), Row(5, "e", PipelineFleetFreshness.Outdated)], result => report = result);

        await cut.InvokeAsync(cut.Instance.UpdateAsync);

        Assert.NotNull(report);
        Assert.Equal(OmniSeverity.Warning, report.Severity);
        // One line for the refusal, one for the pipeline the backend left out (the test localizer drops the arguments).
        Assert.Equal(2, report.Lines.Count);
    }

    [Fact]
    public async Task Update_WhenNothingCanMove_AsksNothingAndSendsNothing()
    {
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions([Row(1, "a", PipelineFleetFreshness.Current)], result => report = result);

        await cut.InvokeAsync(cut.Instance.UpdateAsync);

        Assert.Equal(0, Dialog.OpenCount);
        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
        Assert.NotNull(report);
        Assert.Equal(OmniSeverity.Info, report.Severity);
        Assert.Single(report.Lines);
    }

    [Fact]
    public async Task Update_ARowTheCallerMayNotWrite_IsSkipped()
    {
        var permissions = Services.GetRequiredService<PermissionService>();
        permissions.SetPermissions([], isAdmin: false);
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions([Row(2, "b", PipelineFleetFreshness.Outdated)], result => report = result);

        await cut.InvokeAsync(cut.Instance.UpdateAsync);

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
        Assert.Equal(OmniSeverity.Info, report!.Severity);
    }

    [Fact]
    public async Task Update_ADeclinedConfirmation_SendsNothing()
    {
        Dialog.ConfirmResult = false;
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions([Row(2, "b", PipelineFleetFreshness.Outdated)], result => report = result);

        await cut.InvokeAsync(cut.Instance.UpdateAsync);

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
        Assert.Null(report);
    }

    [Fact]
    public async Task Delete_AsksOnceDestructively_SendsThePickedIds_AndReportsEachPipelineThatStayed()
    {
        _handler.SetJsonResponse(HttpMethod.Post, DeleteUrl, new PipelineBulkDeleteResultDto
        {
            Items =
            [
                new PipelineBulkDeleteItemDto { PipelineId = 3, Outcome = PipelineBulkDeleteOutcome.Deleted },
                new PipelineBulkDeleteItemDto { PipelineId = 4, Outcome = PipelineBulkDeleteOutcome.Forbidden }
            ]
        });
        Dialog.ConfirmResult = true;
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions(
            [Row(3, "c", PipelineFleetFreshness.Current), Row(4, "d", PipelineFleetFreshness.Current)], result => report = result);

        await cut.InvokeAsync(cut.Instance.DeleteAsync);

        Assert.Equal("FleetSelectionDeleteConfirm", Dialog.LastConfirmMessage);
        Assert.True(Dialog.LastConfirmOptions!.Destructive);
        var request = Assert.Single(_handler.RequestDetails, item => item.Method == "POST");
        Assert.Contains("\"pipelineIds\":[3,4]", request.Body, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(report);
        Assert.Equal(OmniSeverity.Warning, report.Severity);
        Assert.Single(report.Lines);
    }

    [Fact]
    public async Task Delete_EveryPipelineDeleted_ReportsSuccessWithNoLine()
    {
        _handler.SetJsonResponse(HttpMethod.Post, DeleteUrl, new PipelineBulkDeleteResultDto
        {
            Items = [new PipelineBulkDeleteItemDto { PipelineId = 3, Outcome = PipelineBulkDeleteOutcome.Deleted }]
        });
        Dialog.ConfirmResult = true;
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions([Row(3, "c", PipelineFleetFreshness.Current)], result => report = result);

        await cut.InvokeAsync(cut.Instance.DeleteAsync);

        Assert.Equal(OmniSeverity.Success, report!.Severity);
        Assert.Empty(report.Lines);
    }

    [Fact]
    public async Task Delete_ADeclinedConfirmation_SendsNothing()
    {
        Dialog.ConfirmResult = false;
        PipelineFleetSelectionReport? report = null;
        var cut = RenderActions([Row(3, "c", PipelineFleetFreshness.Current)], result => report = result);

        await cut.InvokeAsync(cut.Instance.DeleteAsync);

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
        Assert.Null(report);
    }

    [Fact]
    public void TheConfirmationListsTheFirstNamesAndCountsTheRest()
    {
        var cut = RenderActions([], _ => { });
        var rows = Enumerable.Range(1, PipelineFleetSelectionActions.NamesShown + 2)
            .Select(id => Row(id, $"pipeline-{id}", PipelineFleetFreshness.Current))
            .ToList();

        var names = cut.Instance.NamesText(rows);

        Assert.Contains($"pipeline-{PipelineFleetSelectionActions.NamesShown}", names, StringComparison.Ordinal);
        Assert.DoesNotContain($"pipeline-{PipelineFleetSelectionActions.NamesShown + 1}", names, StringComparison.Ordinal);
        Assert.Contains("FleetSelectionAndMore", names, StringComparison.Ordinal);
    }
}
