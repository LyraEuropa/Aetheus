// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Incident of 2026-11-27: the agent's BuildKit container runs under the Docker daemon, outside the agent's
/// cgroup and its MemoryMax. It gets half of the host's memory (and 2 GiB of swap) at creation, and an existing
/// one is bounded in place with docker update.
/// </summary>
public sealed class BuildxBuilderMemoryBoundTests
{
    private readonly IShellRunner _shell = Substitute.For<IShellRunner>();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Limit_IsHalfTheHostMemory()
    {
        Assert.Equal(8192, BuildxBuilderMemoryBound.LimitMiB(16L * 1024 * 1024 * 1024));
        Assert.Null(BuildxBuilderMemoryBound.LimitMiB(null));
        Assert.Equal(
            ["--driver-opt", "memory=8192m", "--driver-opt", "memory-swap=10240m"],
            BuildxBuilderMemoryBound.CreateArguments(8192));
    }

    [Fact]
    public async Task UnboundedContainer_IsUpdatedInPlace()
    {
        Inspect(exitCode: 0, memory: "0");
        _shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(args => args[0] == "update"), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new ShellExecResult(0, string.Empty, string.Empty));

        await BuildxBuilderMemoryBound.ApplyAsync(_shell, "aetheus-vps", 8192, NullLogger.Instance, Ct);

        await _shell.Received(1).RunExecAsync(
            "docker",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[]
            {
                "update", "--memory", "8192m", "--memory-swap", "10240m", "buildx_buildkit_aetheus-vps0"
            })),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task AlreadyBoundedOrAbsentContainer_IsLeftAlone()
    {
        Inspect(exitCode: 0, memory: (8192L * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
        await BuildxBuilderMemoryBound.ApplyAsync(_shell, "aetheus-vps", 8192, NullLogger.Instance, Ct);

        Inspect(exitCode: 1, memory: string.Empty);
        await BuildxBuilderMemoryBound.ApplyAsync(_shell, "aetheus-vps", 8192, NullLogger.Instance, Ct);

        await _shell.DidNotReceive().RunExecAsync(
            "docker", Arg.Is<IReadOnlyList<string>>(args => args[0] == "update"), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    private void Inspect(int exitCode, string memory) =>
        _shell.RunExecAsync("docker", Arg.Is<IReadOnlyList<string>>(args => args[0] == "inspect"), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new ShellExecResult(exitCode, memory + "\n", string.Empty));
}
