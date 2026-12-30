// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Resources;
using Aetheus.Shared.Components.Git;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>Production, 2026-11-21: the wizard run again over a project whose candidate a first pass wrote with QA and production
/// unticked created the QA, the deployment and the fast release, but kept the candidate as it was, so it never ran the QA nor started
/// the deployment. The kept candidate (and nightly) is now brought in line with the choices, said on the summary and applied at the
/// end; and the warnings of the Capabilities step name the branch chosen on the first step, not the repository's default.</summary>
public sealed class PipelineSetupReconcileTests : BunitContext
{
    private const string ProjectPipelines = "api/pipelines?page=1&pageSize=200&projectId=7";
    private const string Reconcile = "api/pipelines/setup/reconcile";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private readonly BunitTestHelper.TestHandler _handler;

    public PipelineSetupReconcileTests() => _handler = BunitTestHelper.RegisterServices(this);

    private void Arrange(PipelineSetupReconcileItemDto candidate, params string[] existing)
    {
        _handler.SetPaginatedJsonResponse("api/projects", [new ProjectDto { Id = 7, Name = "Atlas", DefaultBranch = "main", InternalRepositoryId = 5 }]);
        _handler.SetPaginatedJsonResponse("api/git/repos/5/branches",
            new[] { "main", "develop" }.Select(name => new GitLightBranchDto { Name = name, IsDefault = name == "main" }));
        _handler.SetJsonResponse("api/git/repos/5", new GitLightRepoDto { Id = 5, DefaultBranch = "main" });
        _handler.SetJsonResponse("api/pipelines/templates", new[]
        {
            "application-ci", "application-quality", "application-security", "application-qa", "application-candidate",
            "application-nightly", "application-deploy-prod", "application-deploy-prod-front-back"
        }.Select(name => new PipelineTemplateSummaryDto { Id = name.GetHashCode(StringComparison.Ordinal), Name = name, Version = 1 }).ToList());
        _handler.SetJsonResponse(HttpMethod.Post, "api/pipelines", new PipelineDto { Id = 91 });
        _handler.SetJsonResponse(HttpMethod.Post, "api/pipelines/setup/readiness",
            new PipelineSetupReadinessDto { RepositoryInspected = true, InspectedBranch = "develop" });
        _handler.SetPaginatedJsonResponse(HttpMethod.Get, ProjectPipelines,
            existing.Select((name, index) => new PipelineDto { Id = 300 + index, Name = name, ProjectId = 7 }));
        _handler.SetJsonResponse(HttpMethod.Post, Reconcile, new PipelineSetupReconcileResultDto { Items = [candidate] });
    }

    private static PipelineSetupReconcileItemDto Updated(string name) => new()
    {
        PipelineName = name,
        Outcome = PipelineSetupReconcileOutcome.Updated,
        Changes = [new PipelineSetupReconcileChangeDto { Kind = PipelineSetupReconcileChangeKind.EnableFlag, Name = "APPLICATION_QA_ENABLED", Value = "true" }]
    };

    private async Task<IRenderedComponent<PipelineSetupWizard>> OpenSummaryAsync()
    {
        // The wizard proposes develop (the repository has it) whereas the project's default branch is main.
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/pipelines/setup?projectId=7");
        var cut = Render<PipelineSetupWizard>();
        cut.WaitForAssertion(() => Assert.Contains("Atlas", cut.Markup, StringComparison.Ordinal));
        var wizard = cut.FindComponent<WizardDialog>();
        await cut.InvokeAsync(wizard.Instance.NextStep);
        await PipelineSetupWizardTests.ChooseArchitectureAsync(cut, "application", sameProject: false);
        await cut.InvokeAsync(wizard.Instance.NextStep);
        await cut.InvokeAsync(wizard.Instance.NextStep);
        cut.WaitForAssertion(() => Assert.Contains("setup-summary", cut.Markup, StringComparison.Ordinal));
        return cut;
    }

    private PipelineSetupReconcileRequest[] ReconcileRequests() => [.. _handler.RequestDetails
        .Where(request => request.Method == HttpMethod.Post.Method && request.Url.EndsWith(Reconcile, StringComparison.OrdinalIgnoreCase))
        .Select(request => JsonSerializer.Deserialize<PipelineSetupReconcileRequest>(request.Body!, Web)!)];

    private PipelineSetupReadinessRequest[] ReadinessRequests() => [.. _handler.RequestDetails
        .Where(request => request.Method == HttpMethod.Post.Method && request.Url.EndsWith("api/pipelines/setup/readiness", StringComparison.OrdinalIgnoreCase))
        .Select(request => JsonSerializer.Deserialize<PipelineSetupReadinessRequest>(request.Body!, Web)!)];

    [Fact]
    public async Task ASecondPass_OverAFirstPassCandidate_AsksTheMergeOfTheKeptCandidate_SaysItOnTheSummary_AndAppliesItAtTheEnd()
    {
        Arrange(Updated("atlas-candidate"), "atlas-ci", "atlas-quality", "atlas-security", "atlas-candidate");
        var cut = await OpenSummaryAsync();

        // The summary says which kept pipeline is updated, from a dry run (nothing written yet).
        cut.WaitForAssertion(() => Assert.Equal("Updated",
            cut.Find("[data-testid='setup-reconcile-item'][data-pipeline='atlas-candidate']").GetAttribute("data-outcome")));
        var preview = Assert.Single(ReconcileRequests());
        Assert.True(preview.DryRun);

        await cut.Find(".lyra-wizard__actions button.lyra-wizard__finish").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(2, ReconcileRequests().Length));

        var applied = ReconcileRequests()[1];
        Assert.False(applied.DryRun);
        Assert.Equal(7, applied.ProjectId);
        var candidate = Assert.Single(applied.Targets);
        Assert.Equal("atlas-candidate", candidate.PipelineName);
        Assert.Equal("application-candidate", candidate.TemplateName);
        // The QA is ticked and created in this pass: its flag is switched on, its name given, and the deployment chained.
        Assert.Contains("APPLICATION_QA_ENABLED", candidate.EnabledFlags);
        Assert.Contains(candidate.Variables, variable => variable is { Name: "APPLICATION_QA_PIPELINE", Value: "atlas-qa" });
        Assert.Contains(candidate.Variables, variable => variable is { Name: "APPLICATION_DEPLOY_PIPELINE", Value: "atlas-deploy-prod" });
        Assert.Equal("atlas-deploy-prod", candidate.DeployAfterSuccess);
    }

    [Fact]
    public async Task WhenNoCandidateOrNightlyIsKept_NothingIsAskedOfTheServer()
    {
        Arrange(Updated("atlas-candidate"), "atlas-ci", "atlas-quality");
        var cut = await OpenSummaryAsync();

        await cut.Find(".lyra-wizard__actions button.lyra-wizard__finish").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Contains(_handler.RequestDetails, request =>
            request.Method == HttpMethod.Post.Method && request.Url.EndsWith("api/pipelines", StringComparison.OrdinalIgnoreCase)));

        Assert.Empty(ReconcileRequests());
        Assert.Empty(cut.FindAll("[data-testid='setup-reconcile']"));
    }

    [Fact]
    public async Task AKeptPipelineTheMergeCannotKeepSafely_IsSaidAsKeptAsItIs_NotHidden()
    {
        Arrange(new PipelineSetupReconcileItemDto
        {
            PipelineName = "atlas-candidate",
            Outcome = PipelineSetupReconcileOutcome.Skipped,
            SkipReason = PipelineSetupReconcileSkipReason.UnsupportedLayout,
            Detail = "The value of 'variables' is not a mapping"
        }, "atlas-ci", "atlas-candidate");
        var cut = await OpenSummaryAsync();

        cut.WaitForAssertion(() => Assert.Equal("Skipped",
            cut.Find("[data-testid='setup-reconcile-item'][data-pipeline='atlas-candidate']").GetAttribute("data-outcome")));
    }

    [Fact]
    public async Task TheCapabilitiesWarnings_ReadTheBranchChosenOnTheFirstStep_NotTheRepositorysDefault()
    {
        Arrange(Updated("atlas-candidate"));
        await OpenSummaryAsync();

        var requests = ReadinessRequests();
        Assert.NotEmpty(requests);
        Assert.All(requests, request => Assert.Equal("develop", request.Branch));
    }

    [Fact]
    public void TheTargets_NameWhatNowExists_SwitchOnWhatIsTicked_AndNeverSwitchOffAnything()
    {
        var choices = new PipelineSetupReconcileChoices(
            "oe", "package-web-analytics-dotnet", Rollback: true, Quality: true, Security: true, Qa: true, QaExtended: false,
            SecurityHistory: false, RunDeployAfterCandidate: true);
        IReadOnlyList<PipelineRole> selected =
        [
            new("ci", "application-ci"), new("quality", "application-quality"), new("security", "application-security"),
            new("qa", "application-qa"), new("candidate", "application-candidate"), new("deploy-prod", "application-deploy-prod")
        ];

        var targets = PipelineSetupReconcile.Targets(
            choices, selected, new HashSet<string> { "oe-ci", "oe-quality", "oe-security", "oe-candidate" }, ["qa", "deploy-prod"]);

        var candidate = Assert.Single(targets);
        Assert.Equal("oe-candidate", candidate.PipelineName);
        Assert.Equal(
            ["APPLICATION_ROLLBACK_ENABLED", "APPLICATION_QUALITY_ENABLED", "APPLICATION_SECURITY_ENABLED", "APPLICATION_QA_ENABLED"],
            candidate.EnabledFlags);
        Assert.DoesNotContain("APPLICATION_QA_EXTENDED_ENABLED", candidate.EnabledFlags);
        Assert.Contains(candidate.Variables, variable => variable is { Name: "APPLICATION_QA_PIPELINE", Value: "oe-qa" });
        Assert.DoesNotContain(candidate.Variables, variable => variable.Name == "APPLICATION_QA_EXTENDED_PIPELINE");
        Assert.Equal("oe-deploy-prod", candidate.DeployAfterSuccess);
    }

    [Fact]
    public void WithTheChainUnticked_NoDeploymentIsChained_AndWithoutAKeptCoordinator_NoTargetExists()
    {
        var choices = new PipelineSetupReconcileChoices(
            "oe", "package-web-analytics-dotnet", false, false, false, true, false, false, RunDeployAfterCandidate: false);
        IReadOnlyList<PipelineRole> selected = [new("qa", "application-qa"), new("candidate", "application-candidate"), new("deploy-prod", "application-deploy-prod")];

        var kept = PipelineSetupReconcile.Targets(choices, selected, new HashSet<string> { "oe-candidate" }, ["qa", "deploy-prod"]);
        var none = PipelineSetupReconcile.Targets(choices, selected, new HashSet<string>(), ["qa", "candidate", "deploy-prod"]);

        Assert.Null(Assert.Single(kept).DeployAfterSuccess);
        Assert.Empty(none);
    }

    private static PipelineSetupReconcileItemDto ServerMoved(string name) => new()
    {
        PipelineName = name,
        Outcome = PipelineSetupReconcileOutcome.Updated,
        Changes =
        [
            new PipelineSetupReconcileChangeDto { Kind = PipelineSetupReconcileChangeKind.RemoveServerChoice, Name = "deployServer", Value = "build-host-01.example" },
            new PipelineSetupReconcileChangeDto { Kind = PipelineSetupReconcileChangeKind.RecordServer, Name = "atlas.prod", Value = "build-host-01.example" }
        ]
    };

    /// <summary>All the pipelines the wizard could select, so it has none left to create.</summary>
    private static readonly string[] EveryPipeline =
    [
        "atlas-ci", "atlas-quality", "atlas-security", "atlas-qa", "atlas-qa-extended", "atlas-security-history", "atlas-candidate",
        "atlas-nightly", "atlas-deploy-prod", "atlas-release-fast"
    ];

    [Fact]
    public async Task R24_TheSummaryListsTheUpdateOfTheKeptDeploymentAndFastRelease_AndTheWizardCanApplyItWithNothingToCreate()
    {
        Arrange(Updated("atlas-candidate"), EveryPipeline);
        _handler.SetJsonResponse(HttpMethod.Post, Reconcile, new PipelineSetupReconcileResultDto
        {
            Items = [ServerMoved("atlas-deploy-prod"), ServerMoved("atlas-release-fast")]
        });
        var cut = await OpenSummaryAsync();

        foreach (var name in new[] { "atlas-deploy-prod", "atlas-release-fast" })
            cut.WaitForAssertion(() =>
            {
                var item = cut.Find($"[data-testid='setup-reconcile-item'][data-pipeline='{name}']");
                Assert.Equal("Updated", item.GetAttribute("data-outcome"));
                Assert.Contains("PipelineSetupReconcileUpdated", item.TextContent, StringComparison.Ordinal);
            });
        Assert.True(Assert.Single(ReconcileRequests()).DryRun);

        // Every selected pipeline exists: the only work left is the update, which the finish button still applies.
        Assert.False(cut.Find(".lyra-wizard__actions button.lyra-wizard__finish").HasAttribute("disabled"));
        await cut.Find(".lyra-wizard__actions button.lyra-wizard__finish").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.Equal(2, ReconcileRequests().Length));
        var applied = ReconcileRequests()[1];
        Assert.False(applied.DryRun);
        Assert.DoesNotContain(_handler.RequestDetails, request =>
            request.Method == HttpMethod.Post.Method && request.Url.EndsWith("api/pipelines", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(applied.Targets, target => target is { PipelineName: "atlas-deploy-prod", MoveDeployServerToLibrary: true });
    }

    [Fact]
    public void R24_AKeptDeploymentAndFastRelease_AreAskedToMoveTheirServerChoice_WithTheServerPickedInTheWizard()
    {
        var choices = new PipelineSetupReconcileChoices(
            "oe", "package-web-analytics-dotnet", false, false, false, false, false, false, RunDeployAfterCandidate: false, DeployServer: "build-host-01.example");
        IReadOnlyList<PipelineRole> selected =
        [
            new("ci", "application-ci"), new("deploy-prod", "application-deploy-prod-front-back"), new("release-fast", "application-release-fast")
        ];

        var kept = PipelineSetupReconcile.Targets(choices, selected, new HashSet<string> { "oe-ci", "oe-deploy-prod", "oe-release-fast" }, []);
        var created = PipelineSetupReconcile.Targets(choices, selected, new HashSet<string> { "oe-ci" }, ["deploy-prod", "release-fast"]);

        Assert.Equal(["oe-deploy-prod", "oe-release-fast"], kept.Select(target => target.PipelineName));
        Assert.All(kept, target =>
        {
            Assert.True(target.MoveDeployServerToLibrary);
            Assert.Equal("build-host-01.example", target.DeployServer);
            Assert.Empty(target.EnabledFlags);
            Assert.Null(target.DeployAfterSuccess);
        });
        Assert.Equal("application-deploy-prod-front-back", kept[0].TemplateName);
        Assert.Empty(created);
    }

    [Fact]
    public void R24_TheSentenceOfAnUpdate_SaysTheServerChoiceLeavesTheYaml_AndWhereTheServerIsRecorded()
    {
        var item = ServerMoved("atlas-deploy-prod") with
        {
            Changes =
            [
                .. ServerMoved("atlas-deploy-prod").Changes,
                new PipelineSetupReconcileChangeDto { Kind = PipelineSetupReconcileChangeKind.KeepRecordedServer, Name = "atlas.prod", Value = "vps-other" }
            ]
        };

        var changes = PipelineSetupReconcileText.Changes(new FormatShowingLocalizer(), item);

        Assert.Equal(
            "PipelineSetupReconcileServerChoiceRemoved[deployServer], PipelineSetupReconcileServerRecorded[build-host-01.example|atlas.prod], "
            + "PipelineSetupReconcileServerKept[atlas.prod|vps-other]",
            changes);
        var skipped = PipelineSetupReconcileText.Sentence(new FormatShowingLocalizer(), new PipelineSetupReconcileItemDto
        {
            PipelineName = "atlas-deploy-prod",
            Outcome = PipelineSetupReconcileOutcome.Skipped,
            SkipReason = PipelineSetupReconcileSkipReason.NoProductionLibrary,
            Detail = "atlas.prod"
        });
        Assert.Equal("PipelineSetupReconcileSkipped[atlas-deploy-prod|PipelineSetupReconcileReasonNoProductionLibrary[atlas.prod]]", skipped);
    }

    /// <summary>Each string is its key followed by its arguments, so a test reads which text and which values were used.</summary>
    private sealed class FormatShowingLocalizer : IStringLocalizer<AppStrings>
    {
        private static readonly HashSet<string> TwoArguments = ["PipelineSetupReconcileServerRecorded", "PipelineSetupReconcileServerKept", "PipelineSetupReconcileSkipped"];

        public LocalizedString this[string name] => new(name, name + (TwoArguments.Contains(name) ? "[{0}|{1}]" : "[{0}]"));
        public LocalizedString this[string name, params object[] arguments] => new(name, string.Format(this[name].Value, arguments));
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    // ---- A29-8: a project never put online names its umbrella <prefix>-validation ------------------------------------------------

    private static readonly PipelineSetupReconcileChoices ValidationChoices = new(
        "kit", "package-web-analytics-dotnet", false, false, false, Qa: true, false, false, RunDeployAfterCandidate: true);

    private static readonly IReadOnlyList<PipelineRole> UmbrellaRoles =
        [new("qa", "application-qa"), new("candidate", "application-candidate"), new("deploy-prod", "application-deploy-prod")];

    [Fact]
    public void AKeptValidation_IsBroughtInLineAsTheUmbrella_AndNeverChainsADeployment()
    {
        var targets = PipelineSetupReconcile.Targets(
            ValidationChoices, UmbrellaRoles, new HashSet<string> { "kit-validation" }, ["qa", "deploy-prod"]);

        var kept = Assert.Single(targets);
        Assert.Equal("kit-validation", kept.PipelineName);
        Assert.Null(kept.DeployAfterSuccess);
        Assert.Contains(kept.Variables, variable => variable is { Name: "APPLICATION_CANDIDATE_PIPELINE", Value: "kit-validation" });
    }

    [Fact]
    public void WithBothKept_TheCandidateIsTheUmbrellaBroughtInLine()
    {
        var targets = PipelineSetupReconcile.Targets(
            ValidationChoices, UmbrellaRoles, new HashSet<string> { "kit-validation", "kit-candidate" }, ["qa", "deploy-prod"]);

        var kept = Assert.Single(targets);
        Assert.Equal("kit-candidate", kept.PipelineName);
        Assert.Equal("kit-deploy-prod", kept.DeployAfterSuccess);
    }

    [Fact]
    public void TheDeploymentChain_IsNotOfferedOverAKeptValidation()
    {
        Assert.False(PipelineSetupDeployChain.IsOffered(
            ["deploy-prod"], new HashSet<string> { "kit-validation" }, "kit", ["candidate", "deploy-prod"]));
        Assert.True(PipelineSetupDeployChain.IsOffered(
            ["deploy-prod"], new HashSet<string> { "kit-validation", "kit-candidate" }, "kit", ["candidate", "deploy-prod"]));
    }

    [Fact]
    public async Task ASecondPass_OverAKeptValidation_CreatesNoCandidateBesideIt()
    {
        Arrange(Updated("atlas-validation"), "atlas-ci", "atlas-quality", "atlas-security", "atlas-validation");

        var cut = await OpenSummaryAsync();

        cut.WaitForAssertion(() => Assert.NotEmpty(ReconcileRequests()));
        Assert.Contains(ReconcileRequests()[^1].Targets, target => target.PipelineName == "atlas-validation");
        Assert.DoesNotContain("atlas-candidate", cut.Markup, StringComparison.Ordinal);
    }
}
