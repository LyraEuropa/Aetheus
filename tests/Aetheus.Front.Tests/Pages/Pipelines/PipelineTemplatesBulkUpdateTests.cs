// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Tests.Pages;

/// <summary>R-8: "Update all pipelines" asks once, sends one request for the scope and shows what stayed as it was.</summary>
public sealed class PipelineTemplatesBulkUpdateTests : BunitContext
{
    private const string Url = "api/pipelines/fleet-update/generic-templates";
    private readonly BunitTestHelper.TestHandler _handler;

    public PipelineTemplatesBulkUpdateTests()
    {
        _handler = BunitTestHelper.RegisterServices(this, isAdmin: true);
        BunitTestHelper.UseImmediateDialogs(this);
    }

    private ImmediateDialogService Dialog => (ImmediateDialogService)Services.GetRequiredService<OmniDialogService>();

    [Fact]
    public void Hidden_RendersNoButton()
    {
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters.Add(p => p.Visible, false));

        Assert.Empty(cut.FindAll("[data-testid=update-all-pipelines]"));
    }

    [Fact]
    public void AConfirmedClick_UpdatesTheProjectAndListsWhatStayedAsItWas()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Url, new PipelineFleetBulkUpdateResultDto
        {
            Items =
            [
                Item(1, "w-ci", PipelineFleetBulkUpdateOutcome.Updated),
                Item(2, "w-deploy-prod", PipelineFleetBulkUpdateOutcome.Refused, "changed in the repository"),
                Item(3, "w-qa", PipelineFleetBulkUpdateOutcome.Forbidden)
            ]
        });
        Dialog.ConfirmResult = true;
        var updated = 0;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters
            .Add(p => p.ProjectId, 12)
            .Add(p => p.Visible, true)
            .Add(p => p.Updated, () => updated++));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=update-all-pipelines-result]")));
        var request = Assert.Single(_handler.RequestDetails, item => item.Method == "POST");
        Assert.Contains("\"projectId\":12", request.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("UpdateAllPipelinesConfirm", Dialog.LastConfirmMessage);
        Assert.Equal(1, updated);
        var result = cut.Find("[data-testid=update-all-pipelines-result]");
        // The test localizer returns the key: the title is the result line, the body names the two left untouched.
        Assert.Contains("UpdateAllPipelinesResult", result.TextContent, StringComparison.Ordinal);
        Assert.Equal(2, result.TextContent.Split("UpdateAllPipelinesItem").Length - 1);
        Assert.Equal(OmniSeverity.Warning, cut.FindComponent<OmniAlert>().Instance.Severity);
    }

    [Fact]
    public void ADeclinedConfirmation_SendsNothing()
    {
        Dialog.ConfirmResult = false;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters.Add(p => p.Visible, true));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        Assert.DoesNotContain(_handler.RequestDetails, request => request.Method == "POST");
        Assert.Empty(cut.FindAll("[data-testid=update-all-pipelines-result]"));
    }

    [Fact]
    public void NothingToUpdate_SaysSoWithoutRaisingUpdated()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Url, new PipelineFleetBulkUpdateResultDto());
        Dialog.ConfirmResult = true;
        var updated = 0;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters
            .Add(p => p.Visible, true)
            .Add(p => p.Updated, () => updated++));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        cut.WaitForAssertion(() => Assert.Contains("UpdateAllPipelinesNothing",
            cut.Find("[data-testid=update-all-pipelines-result]").TextContent, StringComparison.Ordinal));
        Assert.Equal(0, updated);
    }

    /// <summary>D18-23b: a request that ends without an answer (the HTTP client's 100 seconds, a body that is not the
    /// result) used to leave the click without any visible effect. It is shown, persistently, and the host reads the list
    /// again because the server may have moved pipelines before it stopped.</summary>
    [Fact]
    public void ARequestThatTimesOut_ShowsAPersistentError_AndReadsTheListAgain()
    {
        _handler.SetAsyncJsonResponse<PipelineFleetBulkUpdateResultDto>(HttpMethod.Post, Url,
            _ => throw new TaskCanceledException("The request was canceled.", new TimeoutException()));
        Dialog.ConfirmResult = true;
        var updated = 0;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters
            .Add(p => p.ProjectId, 12)
            .Add(p => p.Visible, true)
            .Add(p => p.Updated, () => updated++));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=update-all-pipelines-error]")));
        var error = cut.Find("[data-testid=update-all-pipelines-error]");
        Assert.Contains("UpdateAllPipelinesFailed", error.TextContent, StringComparison.Ordinal);
        Assert.Equal(OmniSeverity.Danger, cut.FindComponent<OmniAlert>().Instance.Severity);
        // The failure is not followed by a contradicting "nothing to update".
        Assert.Empty(cut.FindAll("[data-testid=update-all-pipelines-result]"));
        Assert.Equal(1, updated);
    }

    [Fact]
    public void ARefusedRequest_ShowsAPersistentError_NotOnlyAToast()
    {
        _handler.SetResponse(HttpMethod.Post, Url, System.Net.HttpStatusCode.InternalServerError);
        Dialog.ConfirmResult = true;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters.Add(p => p.Visible, true));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=update-all-pipelines-error]")));
    }

    /// <summary>The pipelines the warning names go in small requests, so no single request outlives the client's timeout;
    /// what moved is the sum of the answers, and a failing request stops the run after the ones that answered.</summary>
    [Fact]
    public void TheOutdatedPipelines_GoInChunksOfTwo_AndTheAnswersAreAdded()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Url, new PipelineFleetBulkUpdateResultDto
        {
            Items = [Item(1, "w-ci", PipelineFleetBulkUpdateOutcome.Updated)]
        });
        Dialog.ConfirmResult = true;
        var updated = 0;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters
            .Add(p => p.ProjectId, 12)
            .Add(p => p.Visible, true)
            .Add(p => p.OutdatedPipelines, [Outdated(1, "a"), Outdated(2, "b"), Outdated(3, "c"), Outdated(4, "d"), Outdated(5, "e")])
            .Add(p => p.Updated, () => updated++));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=update-all-pipelines-result]")));
        var bodies = _handler.RequestDetails.Where(item => item.Method == "POST").Select(item => item.Body!).ToList();
        Assert.Equal(3, bodies.Count);
        Assert.Contains("\"pipelineIds\":[1,2]", bodies[0], StringComparison.Ordinal);
        Assert.Contains("\"pipelineIds\":[3,4]", bodies[1], StringComparison.Ordinal);
        Assert.Contains("\"pipelineIds\":[5]", bodies[2], StringComparison.Ordinal);
        Assert.Equal(1, updated);
        Assert.Contains("UpdateAllPipelinesResult", cut.Find("[data-testid=update-all-pipelines-result]").TextContent, StringComparison.Ordinal);
    }

    /// <summary>D18-23b: an outcome the update leaves alone (imported read-only, the organization's own template, no organization)
    /// is told by its localized text only: the server's English reason never reaches the French page. A refusal of the update
    /// path keeps the server's reason (the repository changed, an orphan override), which only the server can name.</summary>
    [Theory]
    [InlineData(PipelineFleetBulkUpdateOutcome.ReadOnlyImport, true)]
    [InlineData(PipelineFleetBulkUpdateOutcome.OrganizationTemplate, true)]
    [InlineData(PipelineFleetBulkUpdateOutcome.NoOrganization, true)]
    [InlineData(PipelineFleetBulkUpdateOutcome.Refused, false)]
    [InlineData(PipelineFleetBulkUpdateOutcome.Forbidden, false)]
    [InlineData(PipelineFleetBulkUpdateOutcome.Changed, false)]
    [InlineData(PipelineFleetBulkUpdateOutcome.Updated, false)]
    public void AnOutcomeLeftAlone_IsExplainedByItsLocalizedTextOnly(PipelineFleetBulkUpdateOutcome outcome, bool explained) =>
        Assert.Equal(explained, PipelineTemplatesBulkUpdate.ExplainsItself(outcome));

    /// <summary>D18-23b: a pipeline the page calls outdated but the update cannot move (imported read-only, the
    /// organization's own template) is named with its outcome, never left out of the answer.</summary>
    [Fact]
    public void APipelineTheUpdateDoesNotMove_IsNamedWithItsOutcome()
    {
        _handler.SetJsonResponse(HttpMethod.Post, Url, new PipelineFleetBulkUpdateResultDto
        {
            Items =
            [
                Item(1, "bw-ci", PipelineFleetBulkUpdateOutcome.OrganizationTemplate, "the organization owns a template of this name"),
                Item(2, "bw-qa", PipelineFleetBulkUpdateOutcome.ReadOnlyImport)
            ]
        });
        Dialog.ConfirmResult = true;
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters.Add(p => p.Visible, true));

        cut.Find("[data-testid=update-all-pipelines]").Click();

        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[data-testid=update-all-pipelines-result]")));
        var result = cut.Find("[data-testid=update-all-pipelines-result]").TextContent;
        // The test localizer returns the key: each of the two pipelines is one listed line (the outcome text is the
        // enum's resource, checked by the resource guard tests).
        Assert.Equal(2, result.Split("UpdateAllPipelinesItem").Length - 1);
        Assert.Equal(OmniSeverity.Warning, cut.FindComponent<OmniAlert>().Instance.Severity);
    }

    [Fact]
    public void OutdatedPipelines_AreNamedInAWarning_EvenForAReaderWithoutTheButton()
    {
        // R-27: pipelines a push created on older template versions are said, not kept silently.
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters
            .Add(p => p.Visible, false)
            .Add(p => p.OutdatedPipelines, [Outdated(1, "ats-ci"), Outdated(2, "ats-deploy-prod")]));

        var warning = cut.Find("[data-testid=outdated-template-pipelines]");
        Assert.Contains("OutdatedTemplatePipelinesTitle", warning.TextContent, StringComparison.Ordinal);
        Assert.Equal(2, warning.TextContent.Split("OutdatedTemplatePipelineItem").Length - 1);
        Assert.Equal(OmniSeverity.Warning, cut.FindComponent<OmniAlert>().Instance.Severity);
        Assert.Empty(cut.FindAll("[data-testid=update-all-pipelines]"));
    }

    [Fact]
    public void ManyOutdatedPipelines_NameTheFirstTenAndCountTheRest()
    {
        var many = Enumerable.Range(1, 13).Select(id => Outdated(id, $"p{id}")).ToList();
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters
            .Add(p => p.Visible, true)
            .Add(p => p.OutdatedPipelines, many));

        var warning = cut.Find("[data-testid=outdated-template-pipelines]");
        Assert.Equal(10, warning.TextContent.Split("OutdatedTemplatePipelineItem").Length - 1);
        Assert.Contains("OutdatedTemplatePipelinesMore", warning.TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void NoOutdatedPipeline_ShowsNoWarning()
    {
        var cut = Render<PipelineTemplatesBulkUpdate>(parameters => parameters.Add(p => p.Visible, true));

        Assert.Empty(cut.FindAll("[data-testid=outdated-template-pipelines]"));
    }

    private static PipelineFleetItemDto Outdated(int id, string name) => new()
    {
        PipelineId = id,
        PipelineName = name,
        TemplateName = "application-deploy-prod",
        PinnedVersion = 6,
        LatestVersion = 36,
        Freshness = PipelineFleetFreshness.Outdated
    };

    private static PipelineFleetBulkUpdateItemDto Item(
        int id, string name, PipelineFleetBulkUpdateOutcome outcome, string? reason = null) => new()
        {
            PipelineId = id,
            PipelineName = name,
            TemplateName = "application-ci",
            FromVersion = 1,
            ToVersion = 3,
            Outcome = outcome,
            Reason = reason
        };
}
