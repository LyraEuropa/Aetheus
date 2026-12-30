// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Bunit;
using AlertsPage = Aetheus.Front.Components.Alerts.Alerts;

namespace Aetheus.Front.Tests.Pages.AlertsExtended;

/// <summary>
/// Extended coverage for Alerts.razor.cs - the GetMetricBadgeStyle / GetSeverityBadgeStyle
/// static badge mappers. CreateAlert / DeleteAlert behaviour lives in AlertEditDialogTests
/// (create POST + close) - they route through Dialog.Confirm which cannot be driven here.
/// </summary>
public class AlertsExtendedTests : BunitContext
{
    private static readonly BindingFlags Stat = BindingFlags.NonPublic | BindingFlags.Static;

    // CreateAlert_WithName_ReturnsWithoutError removed: it never invoked CreateAlert - it only
    // asserted the init GET and the "CPU High" render (a misnamed smoke test). The real create
    // POST is covered by AlertEditDialogTests.Submit_CreateMode_WithName_SendsCreatePost_AndSucceeds.

    // DeleteAlert removed - calls Dialog.Confirm which hangs in bUnit

    // ── GetMetricBadgeStyle - all enum values ─────────────────────────────────

    [Theory]
    [InlineData(MetricType.Cpu, LyraTone.Warning)]
    [InlineData(MetricType.Memory, LyraTone.Accent)]
    [InlineData(MetricType.Disk, LyraTone.Danger)]
    public void GetMetricBadgeStyle_ReturnsExpected(MetricType metric, LyraTone expected)
    {
        var method = typeof(AlertsPage).GetMethod("GetMetricBadgeStyle", Stat)!;
        var result = (LyraTone)method.Invoke(null, [metric])!;
        Assert.Equal(expected, result);
    }

    [Fact]
    public void GetMetricBadgeStyle_Default_ReturnsLight()
    {
        var method = typeof(AlertsPage).GetMethod("GetMetricBadgeStyle", Stat)!;
        var result = (LyraTone)method.Invoke(null, [(MetricType)999])!;
        Assert.Equal(LyraTone.Neutral, result);
    }

    // ── GetSeverityBadgeStyle - all enum values ────────────────────────────────

    [Theory]
    [InlineData(AlertSeverity.Critical, LyraTone.Danger)]
    [InlineData(AlertSeverity.Warning, LyraTone.Warning)]
    [InlineData(AlertSeverity.Info, LyraTone.Accent)]
    public void GetSeverityBadgeStyle_ReturnsExpected(AlertSeverity severity, LyraTone expected)
    {
        var method = typeof(AlertsPage).GetMethod("GetSeverityBadgeStyle", Stat)!;
        var result = (LyraTone)method.Invoke(null, [severity])!;
        Assert.Equal(expected, result);
    }

    [Fact]
    public void GetSeverityBadgeStyle_Default_ReturnsLight()
    {
        var method = typeof(AlertsPage).GetMethod("GetSeverityBadgeStyle", Stat)!;
        var result = (LyraTone)method.Invoke(null, [(AlertSeverity)999])!;
        Assert.Equal(LyraTone.Neutral, result);
    }
}
