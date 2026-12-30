// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using LyraEuropa.Blazor.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Front.Tests.Shared;

/// <summary>Page-fed grids retain headers and existing rows beneath LE's loading bar; unloaded
/// grids must not announce an empty result.</summary>
public sealed class PageFedGridLoadingBarTests : BunitContext
{
    private const string Bar = GridLoadingBarClock.ActiveBar;
    private const string BarRow = "thead > tr.lyra-data-grid__progress";
    private readonly GridLoadingBarClock _clock = new();

    public PageFedGridLoadingBarTests()
    {
        BunitTestHelper.RegisterServices(this);
        Services.AddSingleton<TimeProvider>(_clock);
    }

    [Fact]
    public void PipelineRunsGrid_PageLoad_ShowsTheBarOverTheRowsItHolds()
    {
        var runs = new List<PipelineRunDto>
        {
            new() { Id = 10, BuildNumber = 10, PipelineId = 1, PipelineName = "ci", ProjectId = 1, Status = PipelineStatus.Success }
        };
        var cut = Render<PipelineRunsGrid>(parameters => parameters.Add(p => p.Items, runs));
        Assert.Empty(cut.FindAll(Bar));

        cut.Render(parameters => parameters.Add(p => p.Items, runs).Add(p => p.IsLoading, true));

        Assert.True(cut.FindComponent<LyraDataGrid<PipelineRunTableItem>>().Instance.Busy);
        _clock.LetTheLoadLast();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(Bar)));
        Assert.Contains("#10", cut.Markup, StringComparison.Ordinal);
        Assert.Empty(cut.FindAll(".aetheus-loader"));

        cut.Render(parameters => parameters.Add(p => p.Items, runs).Add(p => p.IsLoading, false));

        Assert.Empty(cut.FindAll(Bar));
        _clock.LetTheBarFinish();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(BarRow)));
        Assert.Contains("#10", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void MonitoredAppsStatusGrid_FirstLoad_ShowsTheBarOverAnEmptyBody_ThenTheEmptyState()
    {
        var cut = Render<MonitoredAppsStatusGrid>(parameters => parameters.Add(p => p.IsLoading, true));

        Assert.True(cut.FindComponent<LyraDataGrid<MonitoredAppStatusDto>>().Instance.Busy);
        Assert.NotEmpty(cut.FindAll("thead th"));
        _clock.LetTheLoadLast();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(Bar)));
        Assert.Empty(cut.FindAll(".empty-state"));
        Assert.Empty(cut.FindAll(".aetheus-loader"));

        cut.Render(parameters => parameters
            .Add(p => p.IsLoading, false)
            .Add(p => p.Applications, new List<MonitoredAppStatusDto>()));

        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(Bar));
            Assert.Single(cut.FindAll(".empty-state"));
        });
        _clock.LetTheBarFinish();
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(BarRow)));
    }

    [Fact]
    public void MonitoredAppsStatusGrid_Reload_KeepsTheApplicationsUnderTheBar()
    {
        var apps = new List<MonitoredAppStatusDto>
        {
            new() { Id = 1, Name = "shop", ProjectId = 1, CurrentStatus = AppHealthStatus.Up }
        };
        var cut = Render<MonitoredAppsStatusGrid>(parameters => parameters
            .Add(p => p.Applications, apps)
            .Add(p => p.IsLoading, true));

        _clock.LetTheLoadLast();
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(Bar)));
        Assert.Contains("shop", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void RowControls_DoNotReachTheRow()
    {
        // SITE-FUNC-HOME-CAPABILITY-001: a link, button or form control in a clickable row stops click and
        // Enter/Space, or the row click runs after its own and wins the navigation.
        var apps = new List<MonitoredAppStatusDto>
        {
            new() { Id = 1, Name = "shop", ProjectId = 1, CurrentStatus = AppHealthStatus.Up }
        };
        var cut = Render<MonitoredAppsStatusGrid>(parameters => parameters.Add(p => p.Applications, apps));
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(RowEventIsolation.ClickableRows)));

        Assert.True(RowEventIsolation.AssertNoRowControlReachesTheRow(cut.FindAll(RowEventIsolation.ClickableRows)) >= 1);
    }
}
