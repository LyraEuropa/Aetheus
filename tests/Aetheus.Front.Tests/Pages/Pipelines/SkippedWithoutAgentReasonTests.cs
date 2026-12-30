// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Front.Components.Pipelines;
using Aetheus.Front.Resources;
using Aetheus.Front.Tests.Pages.Servers;
using Microsoft.Extensions.Localization;

namespace Aetheus.Front.Tests.Pages.Pipelines;

/// <summary>A trigger step skipped for lack of agent (skip_without_agent, user decision 2026-12-21) says why on its badge
/// and in its log panel, in French and in English, through the application's real resource files.</summary>
public sealed class SkippedWithoutAgentReasonTests : IDisposable
{
    private const string English = "Skipped for lack of agent: no Windows agent able to run pipelines was online for 125 s.";

    private readonly CultureInfo _previousUiCulture = CultureInfo.CurrentUICulture;
    private readonly CultureInfo _previousCulture = CultureInfo.CurrentCulture;

    public void Dispose()
    {
        CultureInfo.CurrentUICulture = _previousUiCulture;
        CultureInfo.CurrentCulture = _previousCulture;
    }

    private static PipelineStepRunDto Skipped(string code) => new()
    {
        Status = TaskExecutionStatus.Skipped,
        SkippedReason = StoredProblem.Compose(
            new ProblemDto(code, new Dictionary<string, string>
            {
                ["os"] = "Windows",
                ["pipeline"] = "app-ci-windows",
                ["seconds"] = "125",
                ["run"] = "42"
            }),
            English)
    };

    private static IStringLocalizer<AppStrings> Localizer(string culture)
    {
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        return MailOperationDialogValidationTests.RealLocalizer();
    }

    [Theory]
    [InlineData("TriggerSkippedWithoutAgent", "fr-FR", "aucun agent Windows", "n'a pas été lancé")]
    [InlineData("TriggerSkippedWithoutAgent", "en-US", "no Windows agent", "was not launched")]
    [InlineData("TriggerSkippedChildCancelled", "fr-FR", "aucun agent Windows", "n° 42")]
    [InlineData("TriggerSkippedChildCancelled", "en-US", "no Windows agent", "#42")]
    public void TheTooltipAndTheLogPanel_SayTheReason_InTheUsersLanguage(string code, string culture, string cause, string effect)
    {
        var localizer = Localizer(culture);
        var step = Skipped(code);

        var title = PipelineRunFormatting.StepStatusTitle(step, localizer);
        var panel = PipelineRunLogView.GetEmptyLogsReason(step, localizer);

        Assert.NotNull(title);
        Assert.Contains(cause, title, StringComparison.Ordinal);
        Assert.Contains(effect, title, StringComparison.Ordinal);
        Assert.Contains("125 s", title, StringComparison.Ordinal);
        Assert.Contains("app-ci-windows", title, StringComparison.Ordinal);
        Assert.DoesNotContain("problem:", title, StringComparison.Ordinal);
        Assert.Equal(title, panel);
    }

    [Fact]
    public void AStepSkippedByItsCondition_KeepsSayingItsCondition()
    {
        var localizer = Localizer("fr-FR");
        var step = new PipelineStepRunDto { Status = TaskExecutionStatus.Skipped, SkippedCondition = "eq(variables['X'], 'true')" };

        Assert.Equal("eq(variables['X'], 'true')", PipelineRunFormatting.StepStatusTitle(step, localizer));
        Assert.Contains("eq(variables['X'], 'true')", PipelineRunLogView.GetEmptyLogsReason(step, localizer), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("fr-FR", "runtime .NET")]
    [InlineData("en-US", ".NET runtime")]
    public void TheSecurityRun_SaysThatTheDesktopRuntimeCheckWasNotDone(string culture, string subject)
    {
        var warning = StoredProblem.Compose(
            new ProblemDto("RunWarning_DesktopRuntimeCheckNotDone", []), "the desktop check was not done");

        var text = LaunchProblemText.DescribeStored(warning, Localizer(culture));

        Assert.NotEqual("the desktop check was not done", text);
        Assert.Contains(subject, text, StringComparison.Ordinal);
    }
}
