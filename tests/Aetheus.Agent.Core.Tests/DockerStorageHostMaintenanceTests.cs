// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Configuration;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Production VPS, 2026-12-11: the agent's builder held 30.9 GB under a 15 GB cap (every record younger than the
/// seven-day age filter, which the single prune combined with the cap), the default builder had grown to 83 GB
/// that nothing pruned, and about 240 dangling images had accumulated.
/// </summary>
public sealed class DockerStorageHostMaintenanceTests
{
    private const string AgentBuilder = "aetheus-build-host-01.example";

    [Fact]
    public async Task RunMaintenanceAsync_RecentCacheAboveTheCap_IsBoundedByASizePassWithoutAgeFilter()
    {
        var shell = DockerHost(dedicatedTotal: "30.9GB");
        var service = Build(shell, Options(manageHost: false));

        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);

        var sizePass = PruneCalls(shell, AgentBuilder).Single(args => args.Contains("--max-used-space"));
        Assert.DoesNotContain("--filter", sizePass);
        Assert.Equal("15GB", sizePass[sizePass.ToList().IndexOf("--max-used-space") + 1]);
    }

    [Fact]
    public async Task RunMaintenanceAsync_OwnsTheDefaultBuilderCacheAndDanglingImages_WithinTheSameBounds()
    {
        var shell = DockerHost(dedicatedTotal: "10GB");
        var service = Build(shell, Options(manageHost: true));

        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);

        Assert.Equal(
            HostDockerCacheMaintenance.BoundedPruneArguments("default", 168, Options(manageHost: true))
                .Select(args => string.Join(' ', args)),
            PruneCalls(shell, "default").Select(args => string.Join(' ', args)));
        await shell.Received(1).RunExecAsync("docker",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "image", "prune", "--force" })),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
        AssertNoForbiddenMutation(shell);
    }

    [Fact]
    public async Task RunMaintenanceAsync_DeploymentOnlyTarget_StillBoundsTheHostCacheButNeverItsOwnBuilder()
    {
        var shell = DockerHost(dedicatedTotal: "10GB");
        var options = Options(manageHost: true);
        options.DeploymentOnly = true;
        var service = Build(shell, options);

        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);

        Assert.Equal(2, PruneCalls(shell, "default").Count);
        Assert.Empty(PruneCalls(shell, AgentBuilder));
        AssertNoForbiddenMutation(shell);
    }

    [Fact]
    public async Task RunMaintenanceAsync_HostCacheOff_LeavesTheDefaultBuilderAndImagesAlone()
    {
        var shell = DockerHost(dedicatedTotal: "10GB");
        var service = Build(shell, Options(manageHost: false));

        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);

        await shell.DidNotReceive().RunExecAsync("docker",
            Arg.Is<IReadOnlyList<string>>(args => args.Contains("default") || args.Contains("image")),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task RunMaintenanceAsync_StaleAetheusBuilder_IsReportedOnceAndNeverPruned()
    {
        var shell = DockerHost(
            dedicatedTotal: "10GB",
            volumes: "buildx_buildkit_aetheus-build-host-01.example0_state\nbuildx_buildkit_aetheus-agent0_state\n");
        var logger = new RecordingLogger();
        var service = Build(shell, Options(manageHost: true), logger);

        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);
        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("buildx_buildkit_aetheus-agent0_state", warning.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("aetheus-build-host-01.example0_state", warning.Message, StringComparison.Ordinal);
        Assert.Empty(PruneCalls(shell, "aetheus-agent"));
    }

    [Theory]
    [InlineData("buildx_buildkit_aetheus-build-host-01.example0_state", "")]
    [InlineData("buildx_buildkit_aetheus-agent0_state", "buildx_buildkit_aetheus-agent0_state")]
    [InlineData("buildx_buildkit_aetheus-build-host-01.example-old0_state", "buildx_buildkit_aetheus-build-host-01.example-old0_state")]
    [InlineData("buildx_buildkit_other0_state", "")]
    [InlineData("aetheus-prod-artifacts", "")]
    public void FindStaleBuilderVolumes_KeepsOnlyOtherAetheusBuilders(string volume, string expected) =>
        Assert.Equal(expected, string.Join(',', HostDockerCacheMaintenance.FindStaleBuilderVolumes([volume], AgentBuilder)));

    [Fact]
    public async Task RunMaintenanceAsync_DefaultBuilderPruneFailure_IsObservableAndKeepsTheAgentBuilderBounded()
    {
        var shell = DockerHost(dedicatedTotal: "10GB", defaultPruneExitCode: 1);
        var logger = new RecordingLogger();
        var service = Build(shell, Options(manageHost: true), logger);

        await service.RunMaintenanceAsync("periodic", TestContext.Current.CancellationToken);

        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning
            && entry.Message.Contains("Default builder cache prune failed", StringComparison.Ordinal));
        Assert.Equal(2, PruneCalls(shell, AgentBuilder).Count);
    }

    private static void AssertNoForbiddenMutation(IShellRunner shell)
    {
        var calls = shell.ReceivedCalls()
            .Select(call => call.GetArguments())
            .Where(arguments => arguments.Length > 1 && arguments[1] is IReadOnlyList<string>)
            .Select(arguments => (IReadOnlyList<string>)arguments[1]!)
            .ToList();
        Assert.DoesNotContain(calls, args => args.Contains("system") || args.Contains("container") || args.Contains("rm"));
        Assert.DoesNotContain(calls, args => args.Contains("volume") && !args.Contains("ls"));
        Assert.DoesNotContain(calls, args => args.Contains("image") && (args.Contains("-a") || args.Contains("--all") || args.Contains("rm")));
    }

    private static List<IReadOnlyList<string>> PruneCalls(IShellRunner shell, string builder) =>
        [.. shell.ReceivedCalls()
            .Select(call => call.GetArguments())
            .Where(arguments => arguments.Length > 1 && arguments[1] is IReadOnlyList<string>)
            .Select(arguments => (IReadOnlyList<string>)arguments[1]!)
            .Where(args => args.Count > 3 && args[0] == "buildx" && args[1] == "prune" && args[3] == builder)];

    private static IShellRunner DockerHost(string dedicatedTotal, string volumes = "", int defaultPruneExitCode = 0)
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(call =>
            {
                var args = call.ArgAt<IReadOnlyList<string>>(1);
                if (args is ["buildx", "du", "--builder", "default"])
                    return new ShellExecResult(0, "Reclaimable: 80GB\nTotal: 83GB\n", string.Empty);
                if (args is ["buildx", "du", ..])
                    return new ShellExecResult(0, $"Reclaimable: 1GB\nTotal: {dedicatedTotal}\n", string.Empty);
                if (args is ["volume", "ls", ..])
                    return new ShellExecResult(0, volumes, string.Empty);
                if (args is ["buildx", "prune", "--builder", "default", ..] && defaultPruneExitCode != 0)
                    return new ShellExecResult(defaultPruneExitCode, string.Empty, "unknown flag: --max-used-space");
                return new ShellExecResult(0, "Total: 0B", string.Empty);
            });
        return shell;
    }

    private static DockerStorageMaintenanceOptions Options(bool manageHost) => new()
    {
        DryRun = false,
        BuilderName = AgentBuilder,
        MaxCacheAgeHours = 168,
        PressureUsedPercent = 100,
        MinFreeSpaceGiB = 1,
        NuGetCacheRetentionDays = 0,
        ManageHostDockerCache = manageHost
    };

    private sealed class RecordingLogger : ILogger<DockerStorageMaintenanceService>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();
        public IReadOnlyList<(LogLevel Level, string Message)> Entries => [.. _entries];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => _entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private static DockerStorageMaintenanceService Build(
        IShellRunner shell, DockerStorageMaintenanceOptions storage, ILogger<DockerStorageMaintenanceService>? logger = null) => new(
        shell,
        Microsoft.Extensions.Options.Options.Create(new AetheusAgentOptions { Name = "build-host-01.example", DockerStorageMaintenance = storage }),
        new MemoryAdmissionFixture.FixedMemory(null),
        TimeProvider.System,
        logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DockerStorageMaintenanceService>.Instance);
}
