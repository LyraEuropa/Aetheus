// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using Aetheus.Agent.Core.Functions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// D16-25: <c>ensure-dotnet-sdk</c> accepts an installed SDK as <c>dotnet</c> does under the <c>rollForward</c> and
/// <c>allowPrerelease</c> policy of <c>global.json</c>, and only installs (or fails) when none satisfies it. Production
/// case: <c>oe-diagnostics-ci</c> 5345 and <c>oe-installer-ci</c> 5350 pin 11.0.100 with <c>latestFeature</c> on an agent
/// whose <c>dotnet --version</c> answers 11.0.101; the step used to compare for equality and failed.
/// </summary>
public sealed class EnsureDotnetSdkRollForwardTests : IDisposable
{
    private static readonly byte[] InstallerBytes = Encoding.UTF8.GetBytes("#!/bin/bash\necho fake installer\n");

    private readonly FunctionTestHarness _harness = new("aetheus-dotnet-rollforward");
    private readonly FakeFunctionTools _tools = new();
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);

    public EnsureDotnetSdkRollForwardTests()
    {
        _env["PATH"] = Path.Combine(_harness.Root, "bin");
        // No HOME: a version the policy refuses stops at "HOME is required" before any install, which the tests read as
        // "rejected, the installer would have been needed".
        _env["HOME"] = string.Empty;
    }

    public void Dispose() => _harness.Dispose();

    private static PinnedDownload FakeInstaller =>
        new(new Uri("https://example.invalid/dotnet-install.sh"), Convert.ToHexStringLower(SHA256.HashData(InstallerBytes)));

    public static TheoryData<string, string?, string, bool> Cases => new()
    {
        // The production case.
        { "11.0.100", "latestFeature", "11.0.101", true },
        { "11.0.100", "latestFeature", "11.0.100", true },
        { "11.0.100", "latestFeature", "11.0.200", true },
        { "11.0.100", "latestFeature", "11.1.100", false },
        { "11.0.100", "latestFeature", "10.0.405", false },
        { "11.0.101", "latestFeature", "11.0.100", false },
        // disable: the exact version only.
        { "11.0.100", "disable", "11.0.100", true },
        { "11.0.100", "disable", "11.0.101", false },
        // patch, latestPatch and the default: same feature band, patch level not below.
        { "11.0.100", "patch", "11.0.100", true },
        { "11.0.100", "patch", "11.0.101", true },
        { "11.0.100", "patch", "11.0.200", false },
        { "11.0.101", "patch", "11.0.100", false },
        { "11.0.100", "latestPatch", "11.0.199", true },
        { "11.0.100", "latestPatch", "11.0.200", false },
        { "11.0.100", null, "11.0.101", true },
        { "11.0.100", null, "11.0.200", false },
        { "11.0.100", null, "11.1.100", false },
        // feature: same major and minor, any higher feature band.
        { "11.0.100", "feature", "11.0.101", true },
        { "11.0.100", "feature", "11.0.304", true },
        { "11.0.100", "feature", "11.1.100", false },
        { "11.0.200", "feature", "11.0.101", false },
        // minor and latestMinor: same major, any higher minor.
        { "11.0.100", "minor", "11.3.100", true },
        { "11.0.100", "latestMinor", "11.0.101", true },
        { "11.0.100", "latestMinor", "12.0.100", false },
        { "11.2.100", "latestMinor", "11.1.400", false },
        // major and latestMajor: anything not below.
        { "10.0.100", "major", "11.0.101", true },
        { "10.0.100", "latestMajor", "12.4.300", true },
        { "11.0.100", "latestMajor", "10.0.405", false },
        // The policy name is not case sensitive, as for dotnet.
        { "11.0.100", "LATESTFEATURE", "11.0.101", true },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task InstalledSdk_IsAcceptedExactlyWhenThePolicyAllowsIt(string pinned, string? rollForward, string installed, bool accepted)
    {
        var policy = rollForward is null ? string.Empty : $",\n    \"rollForward\": \"{rollForward}\"";
        _harness.Write("ws/global.json", $"{{\n  \"sdk\": {{\n    \"version\": \"{pinned}\"{policy}\n  }}\n}}");
        var system = _harness.Executable("bin/dotnet");
        _tools.OnRun = (process, _) => Task.FromResult(process.FileName == system ? (0, new[] { installed }) : (1, Array.Empty<string>()));

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        if (accepted)
        {
            Assert.Equal(0, result.ExitCode);
            Assert.Equal(system, variables["DOTNET"]);
            Assert.Empty(_tools.Downloads);
            Assert.DoesNotContain(_tools.Runs, run => run.ArgumentList.Contains("--install-dir"));
            Assert.Equal(installed != pinned, _harness.Log.Any(entry => entry.Line.Contains("rollForward policy", StringComparison.Ordinal)));
        }
        else
        {
            Assert.NotEqual(0, result.ExitCode);
            Assert.EndsWith("HOME is required to install the pinned .NET SDK without root", result.FailureReason, StringComparison.Ordinal);
            Assert.Empty(variables);
        }
    }

    [Theory]
    [InlineData("11.0.101-rc.1.26500.1", "true", true)]
    [InlineData("11.0.101-rc.1.26500.1", null, true)]
    [InlineData("11.0.101-rc.1.26500.1", "false", false)]
    [InlineData("11.0.100-rc.1.26500.1", "true", false)]
    [InlineData("11.0.100", "false", true)]
    public async Task PrereleaseSdk_FollowsAllowPrerelease_AndNeverStandsForItsOwnRelease(string installed, string? allowPrerelease, bool accepted)
    {
        var allow = allowPrerelease is null ? string.Empty : $",\n    \"allowPrerelease\": {allowPrerelease}";
        _harness.Write("ws/global.json", $"{{\n  \"sdk\": {{\n    \"version\": \"11.0.100\",\n    \"rollForward\": \"latestFeature\"{allow}\n  }}\n}}");
        var system = _harness.Executable("bin/dotnet");
        _tools.OnRun = (process, _) => Task.FromResult(process.FileName == system ? (0, new[] { installed }) : (1, Array.Empty<string>()));

        var (result, _) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.Equal(accepted, result.ExitCode == 0);
    }

    [Fact]
    public async Task ManifestWithCommentsAndTrailingCommas_IsReadLikeDotnetReadsIt()
    {
        _harness.Write("ws/global.json", "{\n  // pinned by the repository\n  \"sdk\": {\n    \"version\": \"11.0.100\",\n    \"rollForward\": \"latestFeature\", /* roll */\n  },\n}");
        var system = _harness.Executable("bin/dotnet");
        _tools.OnRun = (process, _) => Task.FromResult(process.FileName == system ? (0, new[] { "11.0.101" }) : (1, Array.Empty<string>()));

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(system, variables["DOTNET"]);
    }

    [Fact]
    public async Task UnknownRollForwardValue_FailsBeforeRunningAnything()
    {
        _harness.Write("ws/global.json", "{\n  \"sdk\": {\n    \"version\": \"11.0.100\",\n    \"rollForward\": \"sideways\"\n  }\n}");
        _harness.Executable("bin/dotnet");

        var (result, _) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.NotEqual(0, result.ExitCode);
        Assert.EndsWith("Unsupported rollForward value 'sideways' in global.json", result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(_tools.Runs);
    }

    [Fact]
    public async Task HostSdkOutsideThePolicy_StillInstallsThePin()
    {
        _env["HOME"] = Path.Combine(_harness.Root, "home");
        _harness.Write("ws/global.json", "{\n  \"sdk\": {\n    \"version\": \"11.0.100\",\n    \"rollForward\": \"latestFeature\"\n  }\n}");
        var system = _harness.Executable("bin/dotnet");
        var bash = _harness.Executable("bin/bash");
        var installDirectory = Path.Combine(_harness.Root, "home", ".aetheus", "dotnet", "11.0.100");
        var installed = Path.Combine(installDirectory, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        _tools.DownloadContent = InstallerBytes;
        _tools.OnRun = (process, _) =>
        {
            if (process.ArgumentList.Contains("--install-dir"))
            {
                File.WriteAllText(installed, string.Empty);
                FunctionTestHarness.MakeExecutable(installed);
                return Task.FromResult((0, new[] { "installer output" }));
            }
            if (process.FileName == system)
                return Task.FromResult((0, new[] { "10.0.405" }));
            return Task.FromResult(process.FileName == installed ? (0, new[] { "11.0.100" }) : (1, Array.Empty<string>()));
        };
        Directory.CreateDirectory(installDirectory);

        var (result, variables) = await _harness.RunAsync(new EnsureDotnetSdkFunction(_tools, FakeInstaller), _env, 30);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(installed, variables["DOTNET"]);
        var install = _tools.Runs.Single(run => run.FileName == bash);
        Assert.Equal(["--version", "11.0.100", "--install-dir", installDirectory, "--no-path"], install.ArgumentList.Skip(1));
    }

    [Theory]
    [InlineData("disable", "11.0.100", "11.0.100", true)]
    [InlineData("disable", "11.0.100", "11.0.101", false)]
    [InlineData("latestPatch", "11.0.100", "11.0.101", true)]
    [InlineData("latestPatch", "11.0.100", "11.0.100-preview.1", false)]
    [InlineData("latestFeature", "11.0.100", "garbage", false)]
    [InlineData("latestFeature", "11.0.100", "", false)]
    public void Accepts_ComparesTheReportedVersionWithThePin(string policy, string pinned, string reported, bool expected) =>
        Assert.Equal(expected, new SdkRollForward(policy, true).Accepts(pinned, reported));

    [Fact]
    public void Read_DefaultsToLatestPatchAndPrereleaseAllowed_AndFallsBackToTheExactPinOnInvalidJson()
    {
        Assert.Equal(new SdkRollForward("latestPatch", true), SdkRollForward.Read("{ \"sdk\": { \"version\": \"11.0.100\" } }").Policy);
        Assert.Equal(new SdkRollForward("latestPatch", true), SdkRollForward.Read("{ }").Policy);
        Assert.Equal(new SdkRollForward("latestMinor", false), SdkRollForward.Read("{ \"sdk\": { \"rollForward\": \"latestMinor\", \"allowPrerelease\": false } }").Policy);
        Assert.Equal(SdkRollForward.Exact, SdkRollForward.Read("not json").Policy);
    }
}
