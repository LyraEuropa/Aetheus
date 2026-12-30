// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Git;
using Aetheus.Front.Components.Projects.ProjectDetailSections;
using Aetheus.Front.Components.Servers.AgentWizard;
using Aetheus.Front.Components.Tasks;
using Aetheus.Front.Tests.TestDoubles;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogsPage = Aetheus.Front.Components.Logs.Logs;

namespace Aetheus.Front.Tests.Pages;

/// <summary>
/// A page left while its live connection opens. The SignalR client then reports an AggregateException of
/// TransportFailedException, which hand-written exception lists did not name: it reached the error boundary of
/// the page the user went to (E2E of 2026-12-23, artifacts and quality sections of a project). Leaving is normal:
/// no error, no warning, the connection disposed. A server whose transports fail while the page is open keeps
/// the report each owner gives it.
/// </summary>
public sealed class LeftDuringHubStartTests : BunitContext
{
    private const int TaskId = 4100;
    private readonly BunitTestHelper.TestHandler _handler;
    private readonly RecordingLogger _log = new();
    private readonly ILoggerFactory _loggers;

    public LeftDuringHubStartTests()
    {
        _handler = BunitTestHelper.RegisterServices(this);
        _loggers = _log.AsFactory();
        Services.AddSingleton(_loggers);
        Services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        Services.AddSingleton<IErrorBoundaryLogger>(new BoundaryLogger(_log));
        _handler.SetJsonResponse("api/artifacts/project/1", new PaginatedResult<PipelineArtifactDto>());
        _handler.SetJsonResponse("api/pipelines/projects/1/quality-trend", new ProjectQualityTrendDto());
        _handler.SetJsonResponse("api/analysis/projects/1/summary", new AnalysisProjectSummaryDto());
        _handler.SetJsonResponse($"api/logs/task/{TaskId}", new List<TaskLogDto>());
        _handler.SetJsonResponse($"api/tasks/{TaskId}",
            new ServerTaskDto { Id = TaskId, ServerId = 9, ServerName = "vps", Name = "Restart", Status = TaskExecutionStatus.Running });
    }

    private AuthStateProvider Auth => Services.GetRequiredService<AuthStateProvider>();

    // Services are added before the provider is first read, so the factories take the provider the helper registers.
    private void UseHubs(bool failing)
    {
        if (failing)
            Services.AddSingleton<HubConnectionFactory>(sp => new TransportFailingHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>(), _loggers));
        else
            Services.AddSingleton<HubConnectionFactory>(sp => new HeldTransportHubConnectionFactory(sp.GetRequiredService<AuthStateProvider>(), _loggers));
    }

    private HeldTransportHubConnectionFactory HeldHubs => (HeldTransportHubConnectionFactory)Services.GetRequiredService<HubConnectionFactory>();

    private static RenderFragment Section(Type component) => builder =>
    {
        builder.OpenComponent(0, component);
        builder.AddAttribute(1, component == typeof(TaskDetail) ? "TaskId" : "ProjectId", component == typeof(TaskDetail) ? TaskId : 1);
        builder.CloseComponent();
    };

    private IRenderedComponent<ErrorBoundary> RenderInsideAnErrorBoundary(Type component) =>
        Render<ErrorBoundary>(parameters => parameters.Add(boundary => boundary.ChildContent, Section(component)));

    private const string Caught = "Caught by the error boundary";

    private Task WhenLoggedOrCaughtAsync(string message) => HangGuard.AwaitAsync(
        _log.WhenLoggedAsync(entry => entry.Message.Contains(message, StringComparison.Ordinal) || entry.Message == Caught, message), message);

    private void AssertNothingCaught() =>
        Assert.Null(_log.Entries.FirstOrDefault(entry => entry.Message == Caught)?.Exception);

    private sealed class BoundaryLogger(ILogger log) : IErrorBoundaryLogger
    {
        public ValueTask LogErrorAsync(Exception exception)
        {
            log.LogError(exception, Caught);
            return ValueTask.CompletedTask;
        }
    }

    private void AssertNothingReported() =>
        Assert.DoesNotContain(_log.Entries, entry => entry.Level >= LogLevel.Warning);

    // A disposed connection refuses to start again: the proof that the owner released it.
    private async Task AssertEveryConnectionDisposedAsync()
    {
        Assert.NotEmpty(HeldHubs.Created);
        foreach (var connection in HeldHubs.Created)
            await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.StartAsync(Xunit.TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(typeof(ProjectArtifactsSection), "ProjectArtifactsSection.OnAfterRenderAsync")]
    [InlineData(typeof(ProjectQualitySection), "ProjectQualitySection.StartRealtimeAsync")]
    [InlineData(typeof(TaskDetail), "TaskDetail.FollowAsync")]
    public async Task APageLeftWhileItsConnectionOpens_ReportsNothing_AndDisposesTheConnection(Type component, string operation)
    {
        UseHubs(failing: false);
        var cut = RenderInsideAnErrorBoundary(component);
        await HangGuard.AwaitAsync(HeldHubs.WhenOpeningAsync(), "the connection opening");

        // The user goes to another page: the boundary stays, its content is replaced.
        cut.Render(parameters => parameters.Add(boundary => boundary.ChildContent, (RenderFragment)(builder => builder.AddContent(0, "next page"))));

        // The start has ended once it is logged, or once it reached the boundary.
        await WhenLoggedOrCaughtAsync(operation);
        AssertNothingCaught();
        Assert.Contains("next page", cut.Markup, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Debug, Assert.Single(_log.Entries, entry => entry.Message.Contains(operation, StringComparison.Ordinal)).Level);
        AssertNothingReported();
        await AssertEveryConnectionDisposedAsync();
    }

    [Theory]
    [InlineData(typeof(ProjectArtifactsSection), "ProjectArtifactsSection.OnAfterRenderAsync", LogLevel.Debug)]
    [InlineData(typeof(ProjectQualitySection), "ProjectQualitySection.StartRealtimeAsync", LogLevel.Debug)]
    [InlineData(typeof(TaskDetail), "[TaskDetail] Log hub connection failed", LogLevel.Warning)]
    public async Task ATransportFailureOnAnOpenPage_IsReportedWithItsCause_AndThePageStays(Type component, string message, LogLevel level)
    {
        UseHubs(failing: true);
        var cut = RenderInsideAnErrorBoundary(component);

        await WhenLoggedOrCaughtAsync(message);
        AssertNothingCaught();
        var line = Assert.Single(_log.Entries, entry => entry.Message.Contains(message, StringComparison.Ordinal));
        Assert.Equal(level, line.Level);
        Assert.IsType<AggregateException>(line.Exception);
    }

    // StartWatching is the click handler of the Watch button.
    private static Task Watch(IRenderedComponent<LogsPage> cut) => cut.InvokeAsync(() =>
    {
        cut.Instance._taskIdFilter = TaskId;
        return cut.Instance.StartWatching();
    });

    [Fact]
    public async Task TheLiveLogsPage_LeftWhileItsConnectionOpens_EndsTheClickQuietly()
    {
        UseHubs(failing: false);
        var cut = Render<LogsPage>();
        var watching = Watch(cut);
        await HangGuard.AwaitAsync(HeldHubs.WhenOpeningAsync(), "the connection opening");

        await DisposeComponentsAsync();
        await HangGuard.AwaitAsync(watching, "the click ending");

        AssertNothingReported();
        await AssertEveryConnectionDisposedAsync();
    }

    [Fact]
    public async Task TheLiveLogsPage_WhoseTransportsFail_StillFailsTheClick()
    {
        UseHubs(failing: true);
        var cut = Render<LogsPage>();

        await Assert.ThrowsAsync<AggregateException>(() => Watch(cut));
    }

    [Fact]
    public async Task AnEntitySubscription_DisposedWhileItsConnectionOpens_EndsQuietly()
    {
        var hubs = UseHeldHubsNow();
        var subscription = new EntityChangeSubscription(hubs, ResourceType.Pipeline, () => Task.CompletedTask);

        await LeaveWhileOpeningAsync(subscription.StartAsync(), subscription);
    }

    [Fact]
    public async Task AnEntitySubscription_WhoseTransportsFail_LogsTheCause()
    {
        await using var subscription = new EntityChangeSubscription(FailingHubsNow(), ResourceType.Pipeline, () => Task.CompletedTask);

        await subscription.StartAsync();

        AssertLogged(LogLevel.Debug, "Pipeline change subscription");
    }

    [Fact]
    public async Task ARepositorySubscription_DisposedWhileItsConnectionOpens_EndsQuietly()
    {
        var hubs = UseHeldHubsNow();
        var subscription = new GitRepositoryRealtimeSubscription(hubs);

        await LeaveWhileOpeningAsync(StartAsync(subscription), subscription);
    }

    [Fact]
    public async Task ARepositorySubscription_WhoseTransportsFail_LogsTheCause()
    {
        await using var subscription = new GitRepositoryRealtimeSubscription(FailingHubsNow());

        await StartAsync(subscription);

        AssertLogged(LogLevel.Debug, "git repository subscription");
    }

    [Fact]
    public async Task ThePendingApprovals_DisposedWhileTheirConnectionOpens_EndQuietly()
    {
        var hubs = UseHeldHubsNow();
        var service = PendingApprovals(hubs);

        await LeaveWhileOpeningAsync(service.EnsureStartedAsync(), service);
    }

    [Fact]
    public async Task ThePendingApprovals_WhoseTransportsFail_StillWarn()
    {
        await using var service = PendingApprovals(FailingHubsNow());

        await service.EnsureStartedAsync();

        AssertLogged(LogLevel.Warning, "[PendingApprovals] realtime subscription failed");
    }

    [Fact]
    public async Task TheAgentDetection_StoppedWhileItsConnectionOpens_EndsQuietly()
    {
        var hubs = UseHeldHubsNow();
        var monitor = new AgentDetectionMonitor(Services.GetRequiredService<ApiClient>(), hubs,
            _loggers.CreateLogger<AgentDetectionMonitor>(), () => Task.CompletedTask, TimeProvider.System);
        var start = monitor.StartAsync(null);
        await HangGuard.AwaitAsync(hubs.WhenOpeningAsync(), "the connection opening");

        await monitor.StopAsync();
        await HangGuard.AwaitAsync(start, "the start ending");

        Assert.Null(monitor.HubError);
        AssertNothingReported();
        await AssertEveryConnectionDisposedAsync();
    }

    [Fact]
    public async Task TheServerPages_LeftWhileTheirConnectionOpens_WarnNothing()
    {
        var hubs = UseHeldHubsNow();
        SetServer();
        var loader = ServerLoader(hubs);
        await loader.EnsureLoadedAsync(7, Xunit.TestContext.Current.CancellationToken);
        await HangGuard.AwaitAsync(hubs.WhenOpeningAsync(), "the connection opening");

        await loader.DisposeAsync();

        await HangGuard.AwaitAsync(_log.WhenLoggedAsync(
            entry => entry.Message.Contains("ServerDetailLoader.StartHubAsync", StringComparison.Ordinal)
                || entry.Message.Contains("Real-time connection unavailable", StringComparison.Ordinal), "the end of the start"), "the start ending");
        AssertNothingReported();
    }

    [Fact]
    public async Task TheServerPages_WhoseTransportsFail_StillWarn()
    {
        var hubs = FailingHubsNow();
        SetServer();
        await using var loader = ServerLoader(hubs);

        await loader.EnsureLoadedAsync(7, Xunit.TestContext.Current.CancellationToken);

        await HangGuard.AwaitAsync(_log.WhenLoggedAsync(entry => entry.Level == LogLevel.Warning, "the warning"), "the warning");
        AssertLogged(LogLevel.Warning, "Real-time connection unavailable for server 7");
    }

    private async Task LeaveWhileOpeningAsync(Task start, IAsyncDisposable owner)
    {
        await HangGuard.AwaitAsync(HeldHubs.WhenOpeningAsync(), "the connection opening");

        await HangGuard.AwaitAsync(owner.DisposeAsync().AsTask(), "the owner disposing");
        await HangGuard.AwaitAsync(start, "the start ending");

        await start;
        AssertNothingReported();
        await AssertEveryConnectionDisposedAsync();
    }

    private void AssertLogged(LogLevel level, string message)
    {
        var line = Assert.Single(_log.Entries, entry => entry.Message.Contains(message, StringComparison.Ordinal));
        Assert.Equal(level, line.Level);
        Assert.IsType<AggregateException>(line.Exception);
    }

    private HeldTransportHubConnectionFactory UseHeldHubsNow()
    {
        UseHubs(failing: false);
        return HeldHubs;
    }

    private HubConnectionFactory FailingHubsNow()
    {
        UseHubs(failing: true);
        return Services.GetRequiredService<HubConnectionFactory>();
    }

    private static Task StartAsync(GitRepositoryRealtimeSubscription subscription)
    {
        Func<Task> nothing = () => Task.CompletedTask;
        return subscription.StartAsync(3, nothing, nothing, nothing, nothing, nothing);
    }

    private PendingApprovalsService PendingApprovals(HubConnectionFactory hubs)
    {
        _handler.SetJsonResponse("api/pipelines/approvals/pending", new List<PendingApprovalDto>());
        return new PendingApprovalsService(Services.GetRequiredService<ApiClient>(), Auth, hubs, _loggers.CreateLogger<PendingApprovalsService>());
    }

    private void SetServer()
    {
        _handler.SetJsonResponse("api/servers/7", new ServerDetailDto
        {
            Id = 7,
            Name = "web-7",
            Hostname = "10.0.0.7",
            IpAddress = "10.0.0.7",
            Status = ServerStatus.Online
        });
        _handler.SetJsonResponse("api/monitoring/servers/7/metrics", new List<ServerMetricDto>());
    }

    private ServerDetailLoader ServerLoader(HubConnectionFactory hubs) => new(
        Services.GetRequiredService<ApiClient>(), hubs, Services.GetRequiredService<NavigationManager>(), _loggers.CreateLogger<ServerDetailLoader>());
}
