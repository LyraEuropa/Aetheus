// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Aetheus.Agent.Core.Functions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// <c>ensure-dotnet-sdk</c> and the runtimes of the lower target frameworks: a repository that multi-targets
/// <c>net10.0;net11.0</c> under an SDK 11 needs <c>Microsoft.NETCore.App</c> and <c>Microsoft.AspNetCore.App</c> 10.0
/// in the SDK's dotnet root to run its net10.0 test host. The host <c>dotnet</c> and the installer are doubles (a fake
/// <c>dotnet --list-runtimes</c> that the fake installer extends), so these tests prove the requests, the idempotence,
/// the target-framework mapping and the failures; the real installer is proved apart, in a container.
/// </summary>
public sealed class EnsureDotnetSdkLowerRuntimesTests : IDisposable
{
    private const string Pinned = "11.0.100";
    private static readonly byte[] InstallerBytes = Encoding.UTF8.GetBytes("#!/bin/bash\necho fake installer\n");

    private readonly FunctionTestHarness _harness = new("aetheus-dotnet-runtimes");
    private readonly FakeFunctionTools _tools = new();
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private readonly string _dotnetRoot;
    private readonly string _system;
    private readonly string _bash;
    private readonly List<string> _runtimes = [];

    public EnsureDotnetSdkLowerRuntimesTests()
    {
        _env["PATH"] = Path.Combine(_harness.Root, "bin");
        _env["HOME"] = Path.Combine(_harness.Root, "home");
        // The SDK is reached through a link in another folder than its dotnet root, as /usr/bin/dotnet is.
        _dotnetRoot = Path.Combine(_harness.Root, "dotnet-root");
        _system = _harness.Executable("bin/dotnet");
        _bash = _harness.Executable("bin/bash");
        _tools.DownloadContent = InstallerBytes;
        Listed("Microsoft.NETCore.App", "11.0.0");
        Listed("Microsoft.AspNetCore.App", "11.0.0");
    }

    public void Dispose() => _harness.Dispose();

    private static PinnedDownload FakeInstaller =>
        new(new Uri("https://example.invalid/dotnet-install.sh"), Convert.ToHexStringLower(SHA256.HashData(InstallerBytes)));

    private void Listed(string framework, string version) =>
        _runtimes.Add($"{framework} {version} [{Path.Combine(_dotnetRoot, "shared", framework)}]");

    private IEnumerable<ProcessStartInfo> InstallRuns => _tools.Runs.Where(run => run.FileName == _bash);

    private static string RuntimeArguments(ProcessStartInfo run) => string.Join(' ', run.ArgumentList.Skip(1));

    /// <summary>The SDK answers <c>--version</c> and <c>--list-runtimes</c>; the installer adds the runtime it was asked for,
    /// unless it exits with <paramref name="installerExit"/> or <paramref name="installsNothing"/>.</summary>
    private void AnswerLikeAHost(string sdkVersion, int installerExit = 0, bool installsNothing = false) =>
        _tools.OnRun = (process, _) =>
        {
            if (process.FileName == _bash)
            {
                var arguments = process.ArgumentList.ToList();
                if (installerExit == 0 && !installsNothing && arguments.Contains("--runtime"))
                {
                    var framework = arguments[arguments.IndexOf("--runtime") + 1] == "aspnetcore" ? "Microsoft.AspNetCore.App" : "Microsoft.NETCore.App";
                    Listed(framework, arguments[arguments.IndexOf("--channel") + 1] + ".9");
                }
                return Task.FromResult((installerExit, new[] { "installer output" }));
            }
            return Task.FromResult(process.ArgumentList.FirstOrDefault() switch
            {
                "--version" => (0, new[] { sdkVersion }),
                "--list-runtimes" => (0, _runtimes.ToArray()),
                _ => (1, Array.Empty<string>())
            });
        };

    private void WriteGlobalJson(string version = Pinned) =>
        _harness.Write("ws/global.json", $"{{ \"sdk\": {{\n  \"version\": \"{version}\" }} }}");

    private void WriteProject(string path, string targetFrameworks, string element = "TargetFrameworks") =>
        _harness.Write(path, $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><{element}>{targetFrameworks}</{element}></PropertyGroup></Project>");

    private Task<(Executors.ExecutorResult Result, Dictionary<string, string> Variables)> RunAsync() =>
        _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env);

    private string FailureReason(Executors.ExecutorResult result)
    {
        Assert.NotEqual(0, result.ExitCode);
        Assert.Equal(PipelineFunctionOperationExecutor.FunctionError, result.FailureCode);
        return result.FailureReason!;
    }

    [Fact]
    public async Task MultiTargetRepository_InstallsBothRuntimesOfTheLowerTarget_IntoTheSdkRoot()
    {
        WriteGlobalJson();
        WriteProject("ws/tests/App.Tests/App.Tests.csproj", "net10.0;net11.0");
        AnswerLikeAHost(Pinned);

        var (result, variables) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal(_system, variables["DOTNET"]);
        var runs = InstallRuns.ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal($"--runtime dotnet --channel 10.0 --install-dir {_dotnetRoot} --no-path", RuntimeArguments(runs[0]));
        Assert.Equal($"--runtime aspnetcore --channel 10.0 --install-dir {_dotnetRoot} --no-path", RuntimeArguments(runs[1]));
        Assert.Equal(FakeInstaller.Source, Assert.Single(_tools.Downloads));
        Assert.Contains(_harness.Log, entry => entry.Line == $"Installing runtime Microsoft.NETCore.App 10.0 in {_dotnetRoot}");
        Assert.Contains(_harness.Log, entry => entry.Line == $"Installing runtime Microsoft.AspNetCore.App 10.0 in {_dotnetRoot}");
    }

    [Fact]
    public async Task RuntimesAlreadyListed_AreSkipped_AndSaidOnTheLog()
    {
        WriteGlobalJson();
        WriteProject("ws/App.Tests.csproj", "net10.0;net11.0");
        Listed("Microsoft.NETCore.App", "10.0.1");
        Listed("Microsoft.AspNetCore.App", "10.0.1");
        AnswerLikeAHost(Pinned);

        var (result, _) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Empty(_tools.Downloads);
        Assert.Empty(InstallRuns);
        Assert.Contains(_harness.Log, entry => entry.Line == $"Runtime Microsoft.NETCore.App 10.0 already present in {_dotnetRoot}");
        Assert.Contains(_harness.Log, entry => entry.Line == $"Runtime Microsoft.AspNetCore.App 10.0 already present in {_dotnetRoot}");
    }

    [Fact]
    public async Task OnlyTheMissingRuntime_IsInstalled()
    {
        WriteGlobalJson();
        WriteProject("ws/App.Tests.csproj", "net10.0;net11.0");
        Listed("Microsoft.NETCore.App", "10.0.1");
        AnswerLikeAHost(Pinned);

        var (result, _) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal($"--runtime aspnetcore --channel 10.0 --install-dir {_dotnetRoot} --no-path", RuntimeArguments(Assert.Single(InstallRuns)));
        Assert.Contains(_harness.Log, entry => entry.Line == $"Runtime Microsoft.NETCore.App 10.0 already present in {_dotnetRoot}");
    }

    [Fact]
    public async Task SingleTargetRepository_RequestsNothingExtra()
    {
        WriteGlobalJson();
        WriteProject("ws/App.csproj", "net11.0", "TargetFramework");
        AnswerLikeAHost(Pinned);

        var (result, variables) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal(_system, variables["DOTNET"]);
        Assert.Empty(_tools.Downloads);
        Assert.Empty(InstallRuns);
        Assert.DoesNotContain(_tools.Runs, run => run.ArgumentList.Contains("--list-runtimes"));
    }

    [Fact]
    public async Task OsSuffixedTargetFramework_MapsToItsBaseVersion()
    {
        WriteGlobalJson();
        WriteProject("ws/App.csproj", "net10.0-windows;net11.0-windows10.0.19041.0");
        AnswerLikeAHost(Pinned);

        var (result, _) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.All(InstallRuns, run => Assert.Contains("10.0", run.ArgumentList));
        Assert.Equal(2, InstallRuns.Count());
    }

    [Fact]
    public async Task NetStandardNetCoreAppAndNetFramework_AreIgnored()
    {
        WriteGlobalJson();
        WriteProject("ws/App.csproj", "netstandard2.0;netcoreapp3.1;net48;net472;net11.0");
        AnswerLikeAHost(Pinned);

        var (result, _) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Empty(InstallRuns);
        Assert.Empty(_tools.Downloads);
    }

    [Fact]
    public async Task SeveralLowerTargets_EachGetBothRuntimes_WithOneInstallerDownload()
    {
        WriteGlobalJson();
        WriteProject("ws/src/Lib/Lib.csproj", "net8.0;net9.0;net11.0");
        WriteProject("ws/tests/Lib.Tests/Lib.Tests.csproj", "net10.0;net11.0");
        AnswerLikeAHost(Pinned);

        var (result, _) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal(6, InstallRuns.Count());
        Assert.Single(_tools.Downloads);
        foreach (var channel in new[] { "8.0", "9.0", "10.0" })
            Assert.Equal(2, InstallRuns.Count(run => run.ArgumentList.Contains(channel)));
    }

    [Fact]
    public async Task InstallerFailure_FailsTheFunction_WithoutPublishingTheSdk()
    {
        WriteGlobalJson();
        WriteProject("ws/App.Tests.csproj", "net10.0;net11.0");
        AnswerLikeAHost(Pinned, installerExit: 3);

        var (result, variables) = await RunAsync();

        Assert.Equal(
            "Function 'ensure-dotnet-sdk' failed: The official .NET runtime Microsoft.NETCore.App 10.0 installer failed with exit code 3",
            FailureReason(result));
        Assert.Empty(variables);
    }

    [Fact]
    public async Task InstallerThatInstalledNothing_IsNotACleanSuccess()
    {
        WriteGlobalJson();
        WriteProject("ws/App.Tests.csproj", "net10.0;net11.0");
        AnswerLikeAHost(Pinned, installsNothing: true);

        var (result, variables) = await RunAsync();

        Assert.Contains("Installation of the runtime Microsoft.NETCore.App 10.0 could not be verified", FailureReason(result), StringComparison.Ordinal);
        Assert.Empty(variables);
    }

    [Fact]
    public async Task InstallerWithAnotherDigest_NeverInstallsARuntime()
    {
        WriteGlobalJson();
        WriteProject("ws/App.Tests.csproj", "net10.0;net11.0");
        _tools.DownloadContent = Encoding.UTF8.GetBytes("tampered");
        AnswerLikeAHost(Pinned);

        var (result, _) = await RunAsync();

        Assert.Contains("does not match its pinned SHA-256", FailureReason(result), StringComparison.Ordinal);
        Assert.Empty(InstallRuns);
    }

    [Fact]
    public async Task ListRuntimesFailing_FailsWithAClearMessage()
    {
        WriteGlobalJson();
        WriteProject("ws/App.Tests.csproj", "net10.0;net11.0");
        _tools.OnRun = (process, _) => Task.FromResult(process.ArgumentList.FirstOrDefault() == "--version"
            ? (0, new[] { Pinned })
            : (1, Array.Empty<string>()));

        var (result, _) = await RunAsync();

        Assert.Contains("--list-runtimes' failed", FailureReason(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChannelResolution_WithoutGlobalJson_AlsoGetsTheLowerRuntimes()
    {
        WriteProject("ws/App.csproj", "net9.0;net10.0");
        _harness.Write("ws/readme.txt", "no manifest");
        _env[PipelineFunctionVariables.ParametersJson] = "{\"project_root\":\".\"}";
        AnswerLikeAHost("10.0.101");
        _runtimes.Clear();
        Listed("Microsoft.NETCore.App", "10.0.0");
        Listed("Microsoft.AspNetCore.App", "10.0.0");

        var (result, variables) = await RunAsync();

        Assert.True(result.ExitCode == 0, result.FailureReason);
        Assert.Equal(_system, variables["DOTNET"]);
        Assert.Equal(2, InstallRuns.Count());
        Assert.All(InstallRuns, run => Assert.Contains("9.0", run.ArgumentList));
    }

    [Fact]
    public void TargetFrameworkProbe_FindAll_ListsEveryModernTargetOnce_LowestFirst()
    {
        _harness.Write("ws/Directory.Build.props", "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>");
        WriteProject("ws/src/Lib/Lib.csproj", "netstandard2.0;net48;net9.0-windows;net5.0");
        WriteProject("ws/tests/Lib.Tests/Lib.Tests.csproj", "net11.0;net9.0");
        WriteProject("ws/src/Old/Old.csproj", "netcoreapp3.1", "TargetFramework");
        WriteProject("ws/bin/Ignored/Ignored.csproj", "net99.0", "TargetFramework");

        Assert.Equal([(5, 0), (8, 0), (9, 0), (11, 0)], DotnetTargetFrameworkProbe.FindAll(_harness.Workspace));
        Assert.Empty(DotnetTargetFrameworkProbe.FindAll(Path.Combine(_harness.Root, "absent")));
    }
}
