// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Front.Components.Pipelines;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>
/// Recette R-24, R-65: the address an approval mail's buttons open is no intermediate page. Signed in, Approve and
/// Reject decide in one POST of the authenticated API, then land on the run page; approving an expired approval
/// lands on the run the server relaunched. Comment, an old link without an action and a reader who is not signed in
/// land on the run page at once, deciding nothing. A refused decision lands there too, sent once.
/// </summary>
public sealed class PipelineApprovalLinkTests : BunitContext
{
    private const string Decide = "api/pipelines/approvals/34/decide";

    private BunitTestHelper.TestHandler _handler = default!;

    private BunitNavigationManager Nav => Services.GetRequiredService<BunitNavigationManager>();

    /// <summary>The backend as the link sees it: the decision answers <paramref name="answer"/>, or 403 when null.</summary>
    private void Backend(PipelineApprovalDto? answer, bool authenticated = true)
    {
        _handler = BunitTestHelper.RegisterServices(this, authenticated);
        _handler.SetJsonResponse("api/pipelines/approvals/pending", new List<PendingApprovalDto>());
        if (answer is null)
            _handler.SetResponse(HttpMethod.Post, Decide, HttpStatusCode.Forbidden);
        else
            _handler.SetAsyncJsonResponse(HttpMethod.Post, Decide, _ => Task.FromResult(answer));
    }

    private static PipelineApprovalDto Decided(ApprovalStatus status, int? relaunchedRunId = null) => new()
    {
        Id = 34,
        PipelineRunId = 12,
        PipelineRunNumber = 5,
        StageName = "Deploy",
        Scope = ApprovalScope.Environment,
        EnvironmentName = "prod",
        Status = status,
        ResolvedByUsername = "alice",
        RelaunchedRunId = relaunchedRunId
    };

    private IRenderedComponent<PipelineApprovalLink> Open(string? action)
    {
        Nav.NavigateTo("http://localhost/pipelines/runs/12/approvals/34" + (action is null ? "" : "?action=" + action));
        return Render<PipelineApprovalLink>(parameters => parameters
            .Add(page => page.RunId, 12)
            .Add(page => page.ApprovalId, 34));
    }

    private List<string?> Posts() => [.. _handler.RequestDetails
        .Where(request => request.Method == "POST" && request.Url.Contains(Decide, StringComparison.Ordinal))
        .Select(request => request.Body)];

    [Theory]
    [InlineData("approve", ApprovalStatus.Approved)]
    [InlineData("reject", ApprovalStatus.Rejected)]
    public void SignedIn_TheLinkDecidesInOneClick_ThenLandsOnTheRunPage(string action, ApprovalStatus decision)
    {
        Backend(Decided(decision));

        var cut = Open(action);

        cut.WaitForAssertion(() => Assert.Equal("http://localhost/pipelines/runs/12", Nav.Uri));
        var body = Assert.Single(Posts());
        Assert.Matches($"\"decision\":(\"{decision}\"|{(int)decision})", body!);
        // The action is spent: a new render decides nothing more.
        cut.Render();
        Assert.Single(Posts());
    }

    [Fact]
    public void ApprovingAnExpiredApproval_LandsOnTheRunTheServerRelaunched()
    {
        Backend(Decided(ApprovalStatus.TimedOut, relaunchedRunId: 40));

        var cut = Open("approve");

        cut.WaitForAssertion(() => Assert.Equal("http://localhost/pipelines/runs/40", Nav.Uri));
        Assert.Single(Posts());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("comment")]
    public void AnOldLinkOrComment_RedirectsToTheRunPage_AndSendsNothing(string? action)
    {
        Backend(Decided(ApprovalStatus.Approved));

        Open(action);

        Assert.Equal("http://localhost/pipelines/runs/12", Nav.Uri);
        Assert.Empty(Posts());
    }

    [Fact]
    public void NotSignedIn_TheLinkDecidesNothing_AndLandsOnTheRunPage()
    {
        Backend(Decided(ApprovalStatus.Approved), authenticated: false);

        Open("approve");

        Assert.Equal("http://localhost/pipelines/runs/12", Nav.Uri);
        Assert.Empty(Posts());
    }

    [Fact]
    public void ARefusedDecision_IsSentOnce_AndStillLandsOnTheRunPage()
    {
        Backend(answer: null);

        var cut = Open("approve");

        cut.WaitForAssertion(() => Assert.Equal("http://localhost/pipelines/runs/12", Nav.Uri));
        cut.Render();
        Assert.Single(Posts());
    }
}
