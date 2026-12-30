// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Components.Releases;
using Aetheus.Front.Resources;
using Aetheus.Front.Tests.Pages.Servers;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Releases;

/// <summary>A release graded B because its Windows CI was skipped for lack of a Windows agent (user decision 2026-12-21) says
/// so wherever its grade is shown, in French and in English, through the application's real resource files.</summary>
public sealed class ReleaseGradeReasonTests : BunitContext
{
    private const string French = "Note B au mieux : la CI Windows a été sautée, aucun agent Windows n’était en ligne";
    private const string EnglishText = "Grade B at best: the Windows CI was skipped, no Windows agent was online";

    private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;

    protected override void Dispose(bool disposing)
    {
        CultureInfo.CurrentUICulture = _previousUiCulture;
        CultureInfo.CurrentCulture = _previousCulture;
        base.Dispose(disposing);
    }

    private static ReleaseDto Capped(string reason = GradeCapReasons.WindowsCiSkippedWithoutAgent) => new()
    {
        Id = 7,
        ProjectId = 1,
        ProjectName = "Demo",
        Version = "0.1.12",
        Status = ReleaseStatus.Published,
        AssuranceGrade = AnalysisGrade.B,
        Deployable = true,
        AssuranceReasons = [new AnalysisGradeReasonDto { Kind = AnalysisGradeReasonKind.GradeCapped, Grade = AnalysisGrade.B, Detail = reason }]
    };

    private BunitTestHelper.TestHandler Arrange(string culture)
    {
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        var handler = BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<IStringLocalizer<AppStrings>>(MailOperationDialogValidationTests.RealLocalizer());
        return handler;
    }

    [Theory]
    [InlineData("fr-FR", French)]
    [InlineData("en-US", EnglishText)]
    public void TheReleasePage_SaysWhyTheGradeIsCapped(string culture, string expected)
    {
        var handler = Arrange(culture);
        handler.SetPaginatedJsonResponse("api/git/repos", Array.Empty<GitLightRepoDto>());
        handler.SetJsonResponse("api/releases/7", Capped());

        var cut = Render<ReleaseDetail>(p => p.Add(c => c.ReleaseId, 7));

        cut.WaitForAssertion(() => Assert.Contains(expected, cut.Find("[data-testid=release-grade-reason]").TextContent, StringComparison.Ordinal));
        Assert.Equal("B", cut.Find("[data-testid=release-grade] .grade-badge").TextContent.Trim());
    }

    [Theory]
    [InlineData("fr-FR", French)]
    [InlineData("en-US", EnglishText)]
    public void TheGateVerdict_SaysItInTheTooltipOfTheGrade(string culture, string expected)
    {
        Arrange(culture);

        var cut = Render<ReleaseGateVerdict>(p => p.Add(c => c.Release, Capped()));

        Assert.Contains(expected, cut.Find(".grade-badge").GetAttribute("title"), StringComparison.Ordinal);
    }

    /// <summary>W6: a run told by hand that its Windows CI was skipped says that, never that an agent was missing.</summary>
    [Theory]
    [InlineData("windows-ci-declared-skipped", "fr-FR", "Note B au mieux : le run a été lancé en déclarant la CI Windows sautée")]
    [InlineData("windows-ci-declared-skipped", "en-US", "Grade B at best: the run was launched declaring the Windows CI skipped")]
    [InlineData("windows-ci-emptied-at-launch", "fr-FR", "Note B au mieux : le run a été lancé sans la CI Windows que le projet déclare")]
    [InlineData("windows-ci-emptied-at-launch", "en-US", "Grade B at best: the run was launched without the Windows CI the project declares")]
    public void ACapDecidedAtTheLaunch_IsSaidInTheLanguageOfTheUser(string reason, string culture, string expected)
    {
        Arrange(culture);

        var cut = Render<ReleaseGateVerdict>(p => p.Add(c => c.Release, Capped(reason)));

        Assert.Contains(expected, cut.Find(".grade-badge").GetAttribute("title"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheReleaseList_SaysItInTheTooltipOfTheGrade()
    {
        var handler = Arrange("fr-FR");
        handler.SetJsonResponse("api/projects", new PaginatedResult<ProjectDto> { Items = [], TotalCount = 0 });
        handler.SetJsonResponse("api/releases", new PaginatedResult<ReleaseDto> { Items = [Capped()], TotalCount = 1 });

        var cut = Render<ReleasesList>();

        cut.WaitForAssertion(() => Assert.Contains(French, cut.Find(".grade-badge").GetAttribute("title"), StringComparison.Ordinal));
    }

    [Fact]
    public void AReasonThatIsNoKnownCode_IsShownAsItIs()
    {
        Arrange("fr-FR");

        var cut = Render<ReleaseGateVerdict>(p => p.Add(c => c.Release, Capped("contrat de charge non exécuté")));

        Assert.Contains("Note B au mieux : contrat de charge non exécuté", cut.Find(".grade-badge").GetAttribute("title"), StringComparison.Ordinal);
    }

    [Fact]
    public void AReleaseGradedA_ShowsNoReason()
    {
        Arrange("fr-FR");

        var cut = Render<ReleaseGateVerdict>(p => p.Add(
            c => c.Release, Capped() with { AssuranceGrade = AnalysisGrade.A, AssuranceReasons = [] }));

        Assert.Equal("Note d'assurance", cut.Find(".grade-badge").GetAttribute("title"));
    }
}
