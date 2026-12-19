// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Projects;

/// <summary> Recette D18-FAIL-DEL: a background deletion cancelled by the backend shutdown (ApplicationStopping) is
/// not a failure and must not log at Error; any other exception, a cancellation that is not the shutdown's (the
/// deletion's time budget) still logs at Error. In every case the project leaves the « being deleted » state. </summary>
public sealed class ProjectDeletionStarterShutdownTests
{
    private static readonly ProjectDeletionScope Scope = new(7, "zz-deleting", 3, [], [], [], [], [], [], [], [], []);

    private readonly IProjectDeletionRepository _repo = Substitute.For<IProjectDeletionRepository>();
    private readonly IProjectDeletionService _deletion = Substitute.For<IProjectDeletionService>();
    private readonly CapturingLogger _logger = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
    private readonly CancellationTokenSource _stopping = new();
    private readonly ProjectDeletionTracker _tracker = new();
    private readonly ProjectDeletionStarter _sut;

    public ProjectDeletionStarterShutdownTests()
    {
        _repo.ResolveScopeAsync(7, Arg.Any<CancellationToken>()).Returns(Scope);
        _repo.CountActiveRunsAsync(Scope, Arg.Any<CancellationToken>()).Returns(0);
        _repo.TryStartDeletionAsync(7, Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(true);
        _repo.EndDeletionAsync(7, Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(true);

        var guards = Substitute.For<IProjectServerCleanupGuardSource>();
        guards.GetAsync(Arg.Any<CancellationToken>())
            .Returns(new ProjectServerCleanupGuards(ServerWriteAccess.None, new HashSet<string>()));
        var services = new ServiceCollection();
        services.AddSingleton(guards);
        services.AddSingleton(_repo);
        services.AddSingleton(_deletion);
        services.AddSingleton(Substitute.For<IAuditActor>());
        services.AddSingleton(Substitute.For<IProjectServerCleanupService>());
        services.AddSingleton(Substitute.For<IAuditService>());
        services.AddSingleton(Substitute.For<IEntityChangeNotifier>());
        var provider = services.BuildServiceProvider();

        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(_stopping.Token);
        _sut = new ProjectDeletionStarter(_repo, guards, _tracker, provider.GetRequiredService<IServiceScopeFactory>(),
            Substitute.For<IAuditService>(), Substitute.For<IEntityChangeNotifier>(), lifetime, _time, _logger);
    }

    [Fact]
    public async Task CancelledByTheShutdown_IsNotAFailure_AndTheProjectLeavesTheDeletingState()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _deletion.DeleteAsync(7, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(2));
            return (ProjectDeletionOutcome?)null;
        });

        Assert.True(await _sut.StartAsync(7, [], "someone", ct));
        await started.Task.WaitAsync(ct);
        await _stopping.CancelAsync();
        await _tracker.WhenIdleAsync().WaitAsync(ct);

        Assert.DoesNotContain(_logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains(_logger.Entries, entry => entry.Level == LogLevel.Information && entry.Message.Contains("interrupted by the backend shutdown", StringComparison.Ordinal));
        await _repo.Received(1).EndDeletionAsync(7, Arg.Any<DateTime>(),
            Arg.Is<string?>(reason => reason != null && reason.Contains("backend stopped", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AnyOtherException_StillLogsAtError()
    {
        var ct = TestContext.Current.CancellationToken;
        _deletion.DeleteAsync(7, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns<ProjectDeletionOutcome?>(_ => throw new InvalidOperationException("Simulated database failure."));

        Assert.True(await _sut.StartAsync(7, [], "someone", ct));
        await _tracker.WhenIdleAsync().WaitAsync(ct);

        var error = Assert.Single(_logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Contains("failed; the project is kept", error.Message, StringComparison.Ordinal);
        Assert.IsType<InvalidOperationException>(error.Exception);
        await _repo.Received(1).EndDeletionAsync(7, Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACancellationThatIsNotTheShutdowns_StillLogsAtError()
    {
        var ct = TestContext.Current.CancellationToken;
        _deletion.DeleteAsync(7, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns<ProjectDeletionOutcome?>(_ => throw new OperationCanceledException("Cancelled by something else."));

        Assert.True(await _sut.StartAsync(7, [], "someone", ct));
        await _tracker.WhenIdleAsync().WaitAsync(ct);

        Assert.Single(_logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.DoesNotContain(_logger.Entries, entry => entry.Message.Contains("interrupted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheTimeBudgetExpiring_StillLogsAtError()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _deletion.DeleteAsync(7, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, call.ArgAt<CancellationToken>(2));
            return (ProjectDeletionOutcome?)null;
        });

        Assert.True(await _sut.StartAsync(7, [], "someone", ct));
        await started.Task.WaitAsync(ct);
        _time.Advance(ProjectDeletionStarter.MaxDuration + TimeSpan.FromSeconds(1));
        await _tracker.WhenIdleAsync().WaitAsync(ct);

        Assert.Single(_logger.Entries, entry => entry.Level == LogLevel.Error);
    }

    [Fact]
    public async Task TheHostWaitsForTheRunningDeletions_OnShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _deletion.DeleteAsync(7, Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            started.SetResult();
            await release.Task;
            return (ProjectDeletionOutcome?)null;
        });
        Assert.True(await _sut.StartAsync(7, [], "someone", ct));
        await started.Task.WaitAsync(ct);

        var waiter = new ProjectDeletionShutdownWaiter(_tracker);
        var stop = waiter.StopAsync(ct);
        Assert.False(stop.IsCompleted);
        release.SetResult();
        await stop.WaitAsync(ct);
        Assert.False(_tracker.IsRunning(7));
    }

    private sealed class CapturingLogger : ILogger<ProjectDeletionStarter>
    {
        private readonly List<Entry> _entries = [];

        public IReadOnlyList<Entry> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add(new Entry(logLevel, formatter(state, exception), exception));
        }

        internal sealed record Entry(LogLevel Level, string Message, Exception? Exception);
    }
}
