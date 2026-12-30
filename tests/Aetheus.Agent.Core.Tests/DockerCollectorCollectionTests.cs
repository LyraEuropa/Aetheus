// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors;
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Behaviour coverage for the collector orchestration. The pure parsing edge cases live in
/// <see cref="DockerCollectorTests"/>; these tests deliberately exercise the five Docker queries,
/// stats enrichment and honest degradation when Docker is unavailable.
/// </summary>
public sealed class DockerCollectorCollectionTests
{
    [Fact]
    public async Task CollectAllAsync_MapsEveryDockerResourceAndEnrichesContainerStats()
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("ps") && !a.Contains("stats")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0,
                "abc123\tapi_web_1\tapi:latest\trunning\tUp 5 minutes\t0.0.0.0:8080->80/tcp\t2026-07-14 09:00:00 +0000 UTC\t\n" +
                "ignored\ttoo-short\n", string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("stats")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0, "abc123\t12.5%\t256MiB / 2GiB\ninvalid\trow\n", string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("images")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0,
                "sha256:1\tapi\tlatest\t120MB\t2026-07-14 08:00:00 +0000 UTC\nshort\trow\n", string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("compose")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0,
                """[{"Name":"api","Status":"running(2)","ConfigFiles":"C:/deploy/docker compose.yml"}]""" + "\n", string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("network")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0, "net1\tapi_default\tbridge\tlocal\tapi\nshort\n", string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("volume")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0, "api_data\tlocal\t/var/lib/docker/volumes/api_data\tapi\nshort\n", string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("inspect") && a.Contains("abc123")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0,
                """{"id":"abc123def456","name":"/api_web_1","image":"api:latest","privileged":true,"pidMode":"","networkMode":"bridge","capAdd":null,"mounts":[],"role":null,"service":null}""" + "\n",
                string.Empty));

        var result = await new DockerCollector(NullLogger<DockerCollector>.Instance, shell).CollectAllAsync(TestContext.Current.CancellationToken);

        var container = Assert.Single(result.Containers);
        Assert.Equal("abc123", container.ContainerId);
        Assert.True(container.SecurityInspected);
        Assert.Equal(DockerContainerRisks.Privileged, container.Risks);
        Assert.Equal("api", container.Project);
        Assert.Equal(12.5, container.CpuPercent);
        Assert.Equal(256, container.MemoryUsageMb);
        Assert.Equal(2048, container.MemoryLimitMb);
        Assert.Equal("api", Assert.Single(result.Images).Repository);
        var stack = Assert.Single(result.ComposeStacks);
        Assert.Equal(2, stack.RunningCount);
        Assert.Equal(2, stack.TotalCount);
        Assert.Equal("C:/deploy/docker compose.yml", stack.ConfigFile);
        Assert.Equal("api", Assert.Single(result.Networks).Project);
        Assert.Equal("api", Assert.Single(result.Volumes).Project);
        await shell.Received(7).RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CollectAllAsync_DockerUnavailable_ReturnsEmptySnapshotInsteadOfThrowing()
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<ShellExecResult>>(_ => throw new InvalidOperationException("docker unavailable"));

        var result = await new DockerCollector(NullLogger<DockerCollector>.Instance, shell).CollectAllAsync(TestContext.Current.CancellationToken);

        Assert.Empty(result.Containers);
        Assert.Empty(result.Images);
        Assert.Empty(result.ComposeStacks);
        Assert.Empty(result.Networks);
        Assert.Empty(result.Volumes);
    }

    /// <summary>INST-27b: Docker missing from the host is a normal state. It is said once, without a stack, and again only
    /// when it changes; one command is tried per reading, not five.</summary>
    [Fact]
    public async Task CollectAllAsync_DockerNotInstalled_SaysItOnceUntilItChanges()
    {
        var installed = false;
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => installed
                ? Task.FromResult(new ShellExecResult(0, string.Empty, string.Empty))
                : throw new System.ComponentModel.Win32Exception(2, "An error occurred trying to start process 'docker'"));
        var logger = new RecordingLogger();
        var sut = new DockerCollector(logger, shell);

        for (var reading = 0; reading < 3; reading++)
            Assert.Empty((await sut.CollectAllAsync(TestContext.Current.CancellationToken)).Containers);

        var (level, message, exception) = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, level);
        Assert.Contains("Docker is not installed", message, StringComparison.Ordinal);
        Assert.Null(exception);
        await shell.Received(3).RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());

        installed = true;
        await sut.CollectAllAsync(TestContext.Current.CancellationToken);
        await sut.CollectAllAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("Docker is installed", logger.Entries[1].Message, StringComparison.Ordinal);

        installed = false;
        await sut.CollectAllAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, logger.Entries.Count);
        Assert.All(logger.Entries, entry => Assert.Equal(LogLevel.Information, entry.Level));
    }

    [Fact]
    public async Task CollectAllAsync_AnyOtherFailureStaysAWarning()
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns<Task<ShellExecResult>>(_ => throw new System.ComponentModel.Win32Exception(13, "Permission denied"));
        var logger = new RecordingLogger();

        await new DockerCollector(logger, shell).CollectAllAsync(TestContext.Current.CancellationToken);

        Assert.Equal(5, logger.Entries.Count);
        Assert.All(logger.Entries, entry => Assert.Equal(LogLevel.Warning, entry.Level));
    }

    private sealed class RecordingLogger : ILogger<DockerCollector>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    [Theory]
    [InlineData("""[{"Name":"web","Status":"running(4)","ConfigFiles":"/srv/web/compose.yml"}]""", "running(4)", 4, 4)]
    [InlineData("""[{"Name":"atlastest-prod","Status":"restarting(1), running(1)","ConfigFiles":"/var/lib/aetheus/atlastest/compose.yml"}]""", "restarting(1), running(1)", 1, 2)]
    [InlineData("""[{"Name":"old","Status":"exited(2)","ConfigFiles":"/srv/old/compose.yml"}]""", "exited(2)", 0, 2)]
    public async Task CollectAllAsync_ComposeStack_KeepsDockerStatusAndCountsEveryContainerState(
        string composeJson, string expectedStatus, int expectedRunning, int expectedTotal)
    {
        var shell = ComposeOnlyShell(composeJson);

        var result = await new DockerCollector(NullLogger<DockerCollector>.Instance, shell).CollectAllAsync(TestContext.Current.CancellationToken);

        var stack = Assert.Single(result.ComposeStacks);
        Assert.Equal(expectedStatus, stack.Status);
        Assert.Equal(expectedRunning, stack.RunningCount);
        Assert.Equal(expectedTotal, stack.TotalCount);
        Assert.StartsWith("/", stack.ConfigFile, StringComparison.Ordinal);
        await shell.Received(1).RunExecAsync("docker",
            Arg.Is<IReadOnlyList<string>>(a => a.SequenceEqual(new[] { "compose", "ls", "-a", "--format", "json" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CollectAllAsync_NoComposeStack_ReturnsEmptyList()
    {
        var shell = ComposeOnlyShell("[]\n");

        var result = await new DockerCollector(NullLogger<DockerCollector>.Instance, shell).CollectAllAsync(TestContext.Current.CancellationToken);

        Assert.Empty(result.ComposeStacks);
    }

    // Incident 2026-12-11: a stack started with several long workspace paths gave a 600+ character ConfigFiles list,
    // over the DTO limit, and the backend refused every heartbeat. The collector keeps whole leading files and names
    // how many were left out.
    [Fact]
    public async Task CollectAllAsync_ComposeConfigFilesOverTheLimit_KeepsWholeLeadingFilesWithinTheLimit()
    {
        var files = Enumerable.Range(0, 8)
            .Select(i => $"/home/aetheus-agent/work/workspaces/pipeline-run-{i:D4}/checkout/deploy/compose/docker-compose.production.yml")
            .ToArray();
        var configFiles = string.Join(",", files);
        Assert.True(configFiles.Length > 600);
        var shell = ComposeOnlyShell($$"""[{"Name":"long","Status":"running(1)","ConfigFiles":"{{configFiles}}"}]""" + "\n");

        var result = await new DockerCollector(NullLogger<DockerCollector>.Instance, shell).CollectAllAsync(TestContext.Current.CancellationToken);

        var stack = Assert.Single(result.ComposeStacks);
        Assert.True(stack.ConfigFile.Length <= DockerComposeStackDto.MaxConfigFileLength, $"length {stack.ConfigFile.Length}");
        // 107-character paths: four fit with the suffix (4 x 107 + 3 commas + ",… (+4 more)" = 443), five would not (551).
        Assert.Equal(string.Join(",", files.Take(4)) + ",… (+4 more)", stack.ConfigFile);
    }

    [Theory]
    [InlineData(500, 500)]
    [InlineData(501, 500)]
    [InlineData(2000, 500)]
    public void FitComposeConfigFiles_SingleFileOverTheLimit_IsCutWithMarker(int length, int expectedLength)
    {
        var value = "/" + new string('a', length - 1);

        var fitted = DockerCollector.FitComposeConfigFiles(value);

        Assert.Equal(expectedLength, fitted.Length);
        if (length <= DockerComposeStackDto.MaxConfigFileLength) Assert.Equal(value, fitted);
        else Assert.Equal(value[..(DockerComposeStackDto.MaxConfigFileLength - 1)] + "…", fitted);
        Assert.Equal(fitted, DockerCollector.FitComposeConfigFiles(value));
    }

    private static IShellRunner ComposeOnlyShell(string composeOutput)
    {
        var shell = Substitute.For<IShellRunner>();
        shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0, string.Empty, string.Empty));
        shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(a => a.Contains("compose")), Arg.Any<CancellationToken>())
            .Returns(new ShellExecResult(0, composeOutput, string.Empty));
        return shell;
    }
}
