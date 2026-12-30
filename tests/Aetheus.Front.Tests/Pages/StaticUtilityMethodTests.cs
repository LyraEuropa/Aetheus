// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.ServerDetailSections;
using PipelinesComp = Aetheus.Front.Components.Shared.PipelineHelper;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// Tests for internal/public static utility methods that return non-badge values
/// (cron validation, run badge delegation, etc.).
/// </summary>
public class StaticUtilityMethodTests
{
    // --- CronSchedulePreview.ValidateCronExpression ---

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateCronExpression_NullOrWhitespace_Invalid(string? expr)
    {
        var (isValid, nextRun, error) = CronSchedulePreview.ValidateCronExpression(expr, TimeProvider.System);
        Assert.False(isValid);
        Assert.Null(nextRun);
        Assert.Null(error);
    }

    [Fact]
    public void ValidateCronExpression_ValidStandard_ReturnsValid()
    {
        var (isValid, nextRun, error) = CronSchedulePreview.ValidateCronExpression("*/5 * * * *", TimeProvider.System);
        Assert.True(isValid);
        Assert.NotNull(nextRun);
        Assert.Null(error);
    }

    [Fact]
    public void ValidateCronExpression_SixFieldWithSeconds_Rejected()
    {
        // The /etc/cron.d preview accepts only five-field schedules.
        var (isValid, nextRun, error) = CronSchedulePreview.ValidateCronExpression("0 */5 * * * *", TimeProvider.System);
        Assert.False(isValid);
        Assert.Null(nextRun);
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("0 0 * * *")]
    [InlineData("0 12 * * MON-FRI")]
    [InlineData("0 0 1 * *")]
    public void ValidateCronExpression_VariousValid_AllValid(string expr)
    {
        var (isValid, _, error) = CronSchedulePreview.ValidateCronExpression(expr, TimeProvider.System);
        Assert.True(isValid);
        Assert.Null(error);
    }

    // --- PipelinesComp.GetRunBadge (delegates to PipelineHelper) ---

    [Theory]
    [InlineData(PipelineStatus.Success, LyraTone.Success)]
    [InlineData(PipelineStatus.Failed, LyraTone.Danger)]
    [InlineData(PipelineStatus.Running, LyraTone.Accent)]
    // Partial uses amber, while cancelled runs use neutral grey.
    [InlineData(PipelineStatus.Cancelled, LyraTone.Warning)]
    [InlineData(PipelineStatus.Partial, LyraTone.Warning)]
    [InlineData(PipelineStatus.Pending, LyraTone.Neutral)]
    public void Pipelines_GetRunBadge_ReturnsExpected(PipelineStatus status, LyraTone expected)
    {
        Assert.Equal(expected, PipelinesComp.GetRunBadge(status));
    }
}
