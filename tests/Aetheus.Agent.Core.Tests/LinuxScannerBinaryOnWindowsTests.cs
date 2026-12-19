// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.InteropServices;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;
using Aetheus.Agent.Core.Services;

namespace Aetheus.Agent.Core.Tests;

/// <summary>PLAN-002 L3 (ADR-065): OpenGrep's verified binary is a Linux x64 executable that only ever runs inside a
/// Linux container, so a Windows x64 agent runs it in the Linux engine of Docker Desktop. Windows has no uid of its own
/// (<see cref="AgentUserIdentity"/> calls libc), so the sandbox gives the fixed non-root
/// <see cref="AgentUserIdentity.WindowsContainerUid"/>:<see cref="AgentUserIdentity.WindowsContainerGid"/> there, as
/// the toolchain containers do.</summary>
public sealed class LinuxScannerBinaryOnWindowsTests
{
    private const string LocalImage =
        "node:22-alpine@sha256:4e5e4d771c83a7427bf92fa7706b43a3bb0e0374ff2583319a4af2e46e05e694";

    private static ScannerManifestEntry Scanner(string runtimeImage) => new()
    {
        Key = "opengrep",
        Version = "1.22.0",
        Execution = "binary",
        RuntimeImage = runtimeImage,
        Memory = "512m",
        Cpus = "1.0"
    };

    [Theory]
    [InlineData(true, false, Architecture.X64, true)]
    [InlineData(false, true, Architecture.X64, true)]
    [InlineData(true, false, Architecture.Arm64, false)]
    [InlineData(false, true, Architecture.Arm64, false)]
    [InlineData(false, false, Architecture.X64, false)]
    public void Supports_LinuxAndWindowsX64Only(bool isLinux, bool isWindows, Architecture architecture, bool expected) =>
        Assert.Equal(expected, LinuxScannerBinaryHost.Supports(isLinux, isWindows, architecture));

    /// <summary>The review of PLAN-002 L3: without <c>--user</c> the Windows sandbox ran as the runtime image's default
    /// user (root). Every host now gives one: the agent's own uid:gid on Linux, the fixed non-root 65532:65532 of the
    /// toolchain containers on Windows.</summary>
    [Fact]
    public void BuildDockerProcess_WithoutAnExplicitUser_AlwaysGivesANonRootIdentity()
    {
        var process = OpenGrepSandbox.BuildDockerProcess(
            Scanner("debian:bookworm-slim@sha256:7b140f374b289a7c2befc338f42ebe6441b7ea838a042bbd5acbfca6ec875818"),
            Path.Combine(Path.GetTempPath(), "opengrep"), [], ["--version"]);

        var args = process.ArgumentList.ToList();
        var expected = OperatingSystem.IsWindows()
            ? "65532:65532"
            : $"{AgentUserIdentity.Uid}:{AgentUserIdentity.Gid}";
        Assert.Equal(["--user", expected], args.Skip(args.IndexOf("--user")).Take(2));
        Assert.Equal(["--network", "none"], args.Skip(args.IndexOf("--network")).Take(2));
        Assert.Equal(["--cap-drop", "ALL"], args.Skip(args.IndexOf("--cap-drop")).Take(2));
        Assert.Contains("--read-only", args);
    }

    [Fact]
    public void ContainerUser_OnAWindowsHost_IsTheFixedNonRootIdentityWithoutCallingLibc() =>
        Assert.Equal("65532:65532", AgentUserIdentity.ContainerUser(isWindowsHost: true));

    /// <summary>Real Docker (explicit: it needs a running Linux engine, Docker Desktop on Windows, and the local image
    /// <see cref="LocalImage"/>). The sandbox of <see cref="OpenGrepSandbox.BuildDockerProcess"/>, built on this host,
    /// runs a Linux executable mounted from a host path (read-only root, no network, every capability dropped) that
    /// reads the read-only source mount and writes its report into the output mount: on Windows, the host path syntax,
    /// the executable bit of a bind-mounted file, and that the non-root identity it is given (65532 on Windows, the agent
    /// uid elsewhere) is the one the process runs as and can still write the output mount, are what this proves.</summary>
    [Fact(Explicit = true)]
    public async Task RealDocker_RunsAMountedLinuxExecutableInTheSandbox()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("aetheus-plan002-sandbox-").FullName;
        try
        {
            var binary = Path.Combine(root, "opengrep");
            await File.WriteAllTextAsync(binary,
                "#!/bin/sh\nset -eu\ntest -f /src/hello.txt\nprintf '{\"ran\":true,\"uid\":\"%s\"}' \"$(id -u)\" > \"$1\"\n", ct);
            var source = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
            await File.WriteAllTextAsync(Path.Combine(source, "hello.txt"), "hello", ct);
            var output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;

            var psi = OpenGrepSandbox.BuildDockerProcess(
                Scanner(LocalImage), binary,
                [new SandboxMount(source, "/src", ReadOnly: true), new SandboxMount(output, "/out", ReadOnly: false)],
                ["/out/report.json"]);
            using var process = Process.Start(psi)!;
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            Assert.True(process.ExitCode == 0, $"docker run exited {process.ExitCode}: {await stderr}");
            var report = await File.ReadAllTextAsync(Path.Combine(output, "report.json"), ct);
            Assert.Contains("\"ran\":true", report, StringComparison.Ordinal);
            var expectedUid = OperatingSystem.IsWindows() ? AgentUserIdentity.WindowsContainerUid : AgentUserIdentity.Uid;
            Assert.Contains($"\"uid\":\"{expectedUid}\"", report, StringComparison.Ordinal);
            TestContext.Current.TestOutputHelper?.WriteLine(report);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
