// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using Aetheus.Back.Components.Monitoring;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;

namespace Aetheus.Back.Tests;

public class MonitoringControllerTests
{
    private readonly IMonitoringService _serviceMock = Substitute.For<IMonitoringService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();
    private readonly MonitoringController _sut;

    public MonitoringControllerTests()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Arg.Any<int>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _sut = new MonitoringController(_serviceMock, _authz);
        _sut.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "1")], "test"))
            }
        };
    }

    [Fact]
    public async Task GetDashboard_ReturnsOkWithDashboard()
    {
        var dashboard = new DashboardOverviewDto { TotalServers = 3, OnlineServers = 2 };
        _serviceMock.GetDashboardAsync(Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>()).Returns(dashboard);

        var result = await _sut.GetDashboard(TestContext.Current.CancellationToken);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var dto = Assert.IsType<DashboardOverviewDto>(okResult.Value);
        Assert.Equal(3, dto.TotalServers);
        Assert.Equal(2, dto.OnlineServers);
    }

    [Theory]
    [InlineData(null, 20)]
    [InlineData(25, 25)]
    [InlineData(100, 100)]
    [InlineData(120, 120)]
    [InlineData(5000, 200)]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    public async Task GetDashboard_RecentRunGroups_DefaultsToTwentyAndIsClampedToOneToTwoHundred(int? asked, int expected)
    {
        _serviceMock.GetDashboardAsync(Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>(), Arg.Any<int>())
            .Returns(new DashboardOverviewDto());

        if (asked is { } groups)
            await _sut.GetDashboard(TestContext.Current.CancellationToken, groups);
        else
            await _sut.GetDashboard(TestContext.Current.CancellationToken);

        await _serviceMock.Received(1).GetDashboardAsync(
            Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<CancellationToken>(), expected);
    }

    [Fact]
    public async Task GetDashboard_UserWithoutRights_PassesEmptyFiltersToService()
    {
        _authz.GetAccessibleResourceIdsAsync(
                Arg.Any<ClaimsPrincipal>(), Arg.Any<ResourceType>(), Permission.Read, Arg.Any<CancellationToken>())
            .Returns([]);
        _serviceMock.GetDashboardAsync(
                Arg.Is<List<int>?>(ids => ids != null && ids.Count == 0),
                Arg.Is<List<int>?>(ids => ids != null && ids.Count == 0),
                Arg.Is<List<int>?>(ids => ids != null && ids.Count == 0),
                Arg.Any<CancellationToken>())
            .Returns(new DashboardOverviewDto());

        var result = await _sut.GetDashboard(TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
        await _serviceMock.Received(1).GetDashboardAsync(
            Arg.Is<List<int>?>(ids => ids != null && ids.Count == 0),
            Arg.Is<List<int>?>(ids => ids != null && ids.Count == 0),
            Arg.Is<List<int>?>(ids => ids != null && ids.Count == 0),
            Arg.Any<CancellationToken>());
    }

    /// <summary>R-46: the enlarged runs page reads its run groups alone, clamped like every list (1..200), under
    /// the reader's own project and pipeline rights.</summary>
    [Theory]
    [InlineData(null, 20)]
    [InlineData(120, 120)]
    [InlineData(5000, 200)]
    [InlineData(0, 1)]
    public async Task GetRecentRuns_ClampsTheGroups_AndPassesTheReadersRights(int? asked, int expected)
    {
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Project, Permission.Read, Arg.Any<CancellationToken>())
            .Returns([3]);
        _authz.GetAccessibleResourceIdsAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Pipeline, Permission.Read, Arg.Any<CancellationToken>())
            .Returns([7, 8]);
        _serviceMock.GetRecentRunsAsync(Arg.Any<List<int>?>(), Arg.Any<List<int>?>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns([new PipelineRunDto { Id = 1 }]);

        var result = asked is { } groups
            ? await _sut.GetRecentRuns(TestContext.Current.CancellationToken, groups)
            : await _sut.GetRecentRuns(TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Single(Assert.IsType<List<PipelineRunDto>>(ok.Value));
        await _serviceMock.Received(1).GetRecentRunsAsync(
            Arg.Is<List<int>?>(ids => ids != null && ids.SequenceEqual(new[] { 3 })),
            Arg.Is<List<int>?>(ids => ids != null && ids.SequenceEqual(new[] { 7, 8 })),
            expected, Arg.Any<CancellationToken>());
        await _serviceMock.DidNotReceiveWithAnyArgs().GetDashboardAsync(default, default, default, TestContext.Current.CancellationToken, default);
    }

    [Fact]
    public async Task GetServerMetrics_ReturnsOkWithMetrics()
    {
        var metrics = new List<ServerMetricDto>
        {
            new() { CpuPercent = 55.0, Timestamp = DateTime.UtcNow }
        };
        _serviceMock.GetServerMetricsAsync(1, 24, Arg.Any<CancellationToken>()).Returns(metrics);

        var result = await _sut.GetServerMetrics(1, 24, TestContext.Current.CancellationToken);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var data = Assert.IsType<List<ServerMetricDto>>(okResult.Value);
        Assert.Single(data);
        Assert.Equal(55.0, data[0].CpuPercent);
    }

    [Fact]
    public async Task GetServerMetrics_DefaultHours_Uses24()
    {
        _serviceMock.GetServerMetricsAsync(1, 24, Arg.Any<CancellationToken>()).Returns([]);

        var result = await _sut.GetServerMetrics(1, ct: TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result.Result);
        await _serviceMock.Received(1).GetServerMetricsAsync(1, 24, Arg.Any<CancellationToken>());
    }
}

