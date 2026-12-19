// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel;
using Aetheus.Agent.Core.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>PLAN-002 L2 (ADR-065): at start, the Windows agent's journal says whether Docker answers it, with which
/// engine, and otherwise the prerequisite of the PC (Docker Desktop started at sign-in, the account in docker-users, or
/// Docker Engine in WSL).</summary>
public sealed class WindowsDockerPrerequisiteCheckTests
{
    private readonly IShellRunner _shell = Substitute.For<IShellRunner>();

    private void Answer(int exitCode, string stdout, string stderr = "") =>
        _shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .Returns(new ShellExecResult(exitCode, stdout, stderr));

    [Fact]
    public async Task ALinuxEngine_IsAvailable()
    {
        Answer(0, "linux 29.10.1\n");

        var (available, message) = await WindowsDockerPrerequisiteCheck.DescribeAsync(_shell, TestContext.Current.CancellationToken);

        Assert.True(available);
        Assert.Contains("Linux engine 29.10.1", message, StringComparison.Ordinal);
        await _shell.Received(1).RunExecAsync("docker",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "info", "--format", "{{.OSType}} {{.ServerVersion}}" })),
            Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>());
    }

    [Fact]
    public async Task AWindowsEngine_CannotRunTheLinuxImages()
    {
        Answer(0, "windows 29.10.1");

        var (available, message) = await WindowsDockerPrerequisiteCheck.DescribeAsync(_shell, TestContext.Current.CancellationToken);

        Assert.False(available);
        Assert.Contains("switch Docker Desktop to Linux containers", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEngineThatDoesNotAnswer_GivesThePrerequisite()
    {
        Answer(1, string.Empty, "error during connect: open //./pipe/docker_engine: Access is denied.\n");

        var (available, message) = await WindowsDockerPrerequisiteCheck.DescribeAsync(_shell, TestContext.Current.CancellationToken);

        Assert.Null(available);
        Assert.Contains("Access is denied", message, StringComparison.Ordinal);
        Assert.Contains("docker-users", message, StringComparison.Ordinal);
        Assert.Contains("Docker Engine installed in WSL", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMissingDockerCommand_GivesThePrerequisite()
    {
        _shell.RunExecAsync("docker", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>(), Arg.Any<TimeSpan?>())
            .ThrowsAsync(new Win32Exception(2, "The system cannot find the file specified."));

        var (available, message) = await WindowsDockerPrerequisiteCheck.DescribeAsync(_shell, TestContext.Current.CancellationToken);

        Assert.Null(available);
        Assert.Contains("could not run", message, StringComparison.Ordinal);
        Assert.Contains("Docker Desktop started at sign-in", message, StringComparison.Ordinal);
    }
}
