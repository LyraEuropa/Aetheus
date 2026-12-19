// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using Aetheus.Agent.Core.Functions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// D16-27: where <c>ensure-dotnet-sdk</c> looks for an installed SDK before installing one. A Windows service account's
/// <c>PATH</c> does not always carry <c>%ProgramFiles%\dotnet</c>, and oe-identity-ci 5370, oe-diagnostics-ci 5345 and
/// oe-installer-ci 5350 ended on the Windows refusal of the installer although the machine held SDK 11.0.101 (pin 11.0.100,
/// <c>latestFeature</c>). Every candidate is judged by the version it reports under the manifest's policy; one that does
/// not conform is said on the log and skipped, and the refusal stays when none conforms.
/// </summary>
public sealed class EnsureDotnetSdkHostLookupTests : IDisposable
{
    private static readonly byte[] InstallerBytes = Encoding.UTF8.GetBytes("#!/bin/bash\necho fake installer\n");
    private static readonly string Executable = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";

    private readonly FunctionTestHarness _harness = new("aetheus-dotnet-hostlookup");
    private readonly FakeFunctionTools _tools = new() { IsWindows = true };
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);

    public EnsureDotnetSdkHostLookupTests()
    {
        // A PATH without any dotnet, and no HOME: a candidate that does not conform stops at "HOME is required".
        _env["PATH"] = Path.Combine(_harness.Root, "emptybin");
        _env["HOME"] = string.Empty;
        _harness.Write("ws/global.json", "{\n  \"sdk\": {\n    \"version\": \"11.0.100\",\n    \"rollForward\": \"latestFeature\",\n    \"allowPrerelease\": false\n  }\n}");
        Directory.CreateDirectory(_env["PATH"]);
    }

    public void Dispose() => _harness.Dispose();

    private static PinnedDownload FakeInstaller =>
        new(new Uri("https://example.invalid/dotnet-install.sh"), Convert.ToHexStringLower(SHA256.HashData(InstallerBytes)));

    private string Host(string folder, string reports)
    {
        var path = _harness.Executable($"{folder}/{Executable}");
        var previous = _tools.OnRun;
        _tools.OnRun = (process, token) =>
            process.FileName == path ? Task.FromResult((0, new[] { reports })) : previous(process, token);
        return path;
    }

    [Fact]
    public async Task WindowsSdkUnderProgramFiles_IsFoundWhenThePathCarriesNone()
    {
        _env["ProgramFiles"] = Path.Combine(_harness.Root, "pf");
        var installed = Host("pf/dotnet", "11.0.101");

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(installed, variables["DOTNET"]);
        Assert.Empty(_tools.Downloads);
    }

    [Fact]
    public async Task SdkUnderDotnetRoot_IsFoundWhenThePathCarriesNone()
    {
        _env["DOTNET_ROOT"] = Path.Combine(_harness.Root, "root");
        var installed = Host("root", "11.0.200");

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(installed, variables["DOTNET"]);
    }

    [Fact]
    public async Task NonConformingPathSdk_IsSaidAndSkipped_ForTheMachineWideOneThatConforms()
    {
        _env["PATH"] = Path.Combine(_harness.Root, "bin");
        _env["ProgramFiles"] = Path.Combine(_harness.Root, "pf");
        var onPath = Host("bin", "10.0.405");
        var installed = Host("pf/dotnet", "11.0.101");

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(installed, variables["DOTNET"]);
        Assert.Contains(_harness.Log, entry => entry.Line == $"{onPath}: SDK 10.0.405 does not satisfy pinned .NET SDK 11.0.100");
    }

    [Fact]
    public async Task ProgramFiles_IsNotLookedAtOutsideWindows()
    {
        _tools.IsWindows = false;
        _env["ProgramFiles"] = Path.Combine(_harness.Root, "pf");
        Host("pf/dotnet", "11.0.101");

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Empty(variables);
    }

    [Fact]
    public async Task NoConformingSdkOnAWindowsAgent_StillFailsLoudlyWithTheRefusal()
    {
        _env["HOME"] = Path.Combine(_harness.Root, "home");
        _env["ProgramFiles"] = Path.Combine(_harness.Root, "pf");
        var tooOld = Host("pf/dotnet", "10.0.405");

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("this Windows agent installs nothing", result.FailureReason, StringComparison.Ordinal);
        Assert.Contains($"{tooOld}: SDK 10.0.405 does not satisfy pinned .NET SDK 11.0.100", _harness.Log.Select(entry => entry.Line));
        Assert.Empty(_tools.Downloads);
        Assert.Empty(variables);
    }
}
