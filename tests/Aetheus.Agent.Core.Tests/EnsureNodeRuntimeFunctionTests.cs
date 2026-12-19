// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Aetheus.Agent.Core.Functions;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// The <c>ensure-node-runtime</c> function, port of the former <c>ensure-node-runtime.sh</c> script, run
/// through the real executor: the pinned host <c>node</c> published as <c>NODE</c> with its directory as
/// <c>NODE_BIN_DIR</c>, the pinned archive installed under <c>$HOME/.aetheus</c> otherwise, and the
/// script's refusals. The resolution rules themselves are <see cref="PinnedNodeRuntime"/>'s, also
/// exercised by <see cref="RestoreJavaScriptAnalysisDependenciesFunctionTests"/>.
/// </summary>
public sealed class EnsureNodeRuntimeFunctionTests : IDisposable
{
    private static readonly byte[] ArchiveBytes = Encoding.UTF8.GetBytes("fake node archive");

    private readonly FunctionTestHarness _harness = new("aetheus-ensure-node");
    private readonly FakeFunctionTools _tools = new();
    private readonly Dictionary<string, string> _env = new(StringComparer.Ordinal);
    private string _reportedVersion = "v" + PinnedNodeRuntime.Version;

    public EnsureNodeRuntimeFunctionTests()
    {
        _env["PATH"] = Path.Combine(_harness.Root, "bin");
        _env["HOME"] = Path.Combine(_harness.Root, "home");
        _tools.OnRun = Answer;
        _tools.DownloadContent = ArchiveBytes;
    }

    public void Dispose() => _harness.Dispose();

    private static PinnedDownload FakeArchive =>
        new(new Uri("https://example.invalid/node.tar.gz"), Convert.ToHexStringLower(SHA256.HashData(ArchiveBytes)));

    /// <summary>A host node reports <see cref="_reportedVersion"/>, an installed one the pinned version;
    /// tar lays out bin/node in the staging directory.</summary>
    private Task<(int, string[])> Answer(ProcessStartInfo process, CancellationToken _)
    {
        var name = Path.GetFileName(process.FileName);
        if (name is "node" or "node.exe")
            return Task.FromResult((0, new[] { process.FileName.StartsWith(Path.Combine(_harness.Root, "bin"), StringComparison.Ordinal) ? _reportedVersion : "v" + PinnedNodeRuntime.Version }));
        if (name == "tar")
        {
            var node = Path.Combine(process.ArgumentList[^1], "bin", "node");
            Directory.CreateDirectory(Path.GetDirectoryName(node)!);
            File.WriteAllText(node, string.Empty);
            FunctionTestHarness.MakeExecutable(node);
            return Task.FromResult((0, Array.Empty<string>()));
        }
        return Task.FromResult((127, Array.Empty<string>()));
    }

    private Task<(Executors.ExecutorResult Result, Dictionary<string, string> Variables)> RunAsync() =>
        _harness.RunAsync(new EnsureNodeRuntimeFunction(_tools, FakeArchive), _env);

    [Fact]
    public async Task PinnedHostNode_IsPublishedWithItsDirectory()
    {
        var node = _harness.Executable("bin/node");

        var (result, variables) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(node, variables["NODE"]);
        Assert.Equal(Path.Combine(_harness.Root, "bin"), variables["NODE_BIN_DIR"]);
        Assert.Empty(_tools.Downloads);
    }

    [Fact]
    public async Task OtherHostVersion_OnLinuxX64_InstallsThePinnedArchiveUnderHome()
    {
        _harness.Executable("bin/node");
        _harness.Executable("bin/tar");
        _reportedVersion = "v22.0.0";
        _tools.IsLinuxX64 = true;

        var (result, variables) = await RunAsync();

        Assert.Equal(0, result.ExitCode);
        var installed = Path.Combine(_harness.Root, "home", ".aetheus", $"node-v{PinnedNodeRuntime.Version}-linux-x64", "bin", "node");
        Assert.Equal(installed, variables["NODE"]);
        Assert.Equal(Path.GetDirectoryName(installed), variables["NODE_BIN_DIR"]);
        Assert.Single(_tools.Downloads);
    }

    [Fact]
    public async Task NoPinnedNode_OutsideLinuxX64_FailsLikeTheScriptWithoutPublishing()
    {
        _reportedVersion = "v22.0.0";
        _harness.Executable("bin/node");

        var (result, variables) = await RunAsync();

        Assert.Equal(PipelineFunctionOperationExecutor.FunctionError, result.FailureCode);
        Assert.EndsWith($"Pinned Node.js {PinnedNodeRuntime.Version} bootstrap supports Linux x86_64 and Windows x64 only", result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(variables);
    }

    /// <summary>O-16 (ADR-064): a Windows x64 agent gets the official win-x64 zip of the same version, pinned by its
    /// own digest, whose runtime is node.exe at the root of the archive's single top directory.</summary>
    [Fact]
    public void WindowsX64_SelectsTheOfficialWinX64ZipOfThePinnedVersion()
    {
        var platform = PinnedNodeRuntime.PlatformOf(new FakeFunctionTools { IsWindowsX64 = true });

        Assert.NotNull(platform);
        Assert.Equal($"node-v{PinnedNodeRuntime.Version}-win-x64", platform.DirectoryName);
        Assert.Equal($"https://nodejs.org/dist/v{PinnedNodeRuntime.Version}/node-v{PinnedNodeRuntime.Version}-win-x64.zip", platform.Archive.Source.ToString());
        Assert.Equal(PinnedNodeRuntime.WindowsX64Sha256, platform.Archive.Sha256);
        Assert.NotEqual(PinnedNodeRuntime.LinuxX64Sha256, platform.Archive.Sha256);
        Assert.Equal("node.exe", platform.Executable);
        Assert.True(platform.IsZip);
    }

    [Fact]
    public void LinuxX64_KeepsTheOfficialLinuxArchive()
    {
        var platform = PinnedNodeRuntime.PlatformOf(new FakeFunctionTools { IsLinuxX64 = true });

        Assert.NotNull(platform);
        Assert.Equal(PinnedNodeRuntime.OfficialArchive, platform.Archive);
        Assert.Equal(Path.Combine("bin", "node"), platform.Executable);
        Assert.False(platform.IsZip);
    }

    [Fact]
    public void AnotherPlatform_HasNoPinnedNode() =>
        Assert.Null(PinnedNodeRuntime.PlatformOf(new FakeFunctionTools()));

    [Fact]
    public async Task OtherHostVersion_OnWindowsX64_InstallsThePinnedZipUnderHomeWithoutTar()
    {
        _harness.Executable("bin/node");
        _reportedVersion = "v22.0.0";
        _tools.IsWindowsX64 = true;
        var zip = WindowsArchive();
        _tools.DownloadContent = zip;

        var (result, variables) = await _harness.RunAsync(new EnsureNodeRuntimeFunction(_tools, Pinned(zip)), _env);

        Assert.Equal(0, result.ExitCode);
        var directory = Path.Combine(_harness.Root, "home", ".aetheus", $"node-v{PinnedNodeRuntime.Version}-win-x64");
        Assert.Equal(Path.Combine(directory, "node.exe"), variables["NODE"]);
        Assert.Equal(directory, variables["NODE_BIN_DIR"]);
        Assert.True(File.Exists(Path.Combine(directory, "npm.cmd")), "The whole archive is installed, not only node.exe.");
        Assert.Single(_tools.Downloads);
        Assert.DoesNotContain(_tools.Runs, run => Path.GetFileName(run.FileName) == "tar");
        Assert.Equal([$"node-v{PinnedNodeRuntime.Version}-win-x64"], Directory.GetFileSystemEntries(Path.GetDirectoryName(directory)!).Select(Path.GetFileName));
    }

    [Fact]
    public async Task OnWindowsX64_WithoutHome_InstallsUnderTheUserProfile()
    {
        _env["HOME"] = string.Empty;
        _env["USERPROFILE"] = Path.Combine(_harness.Root, "profile");
        _tools.IsWindowsX64 = true;
        var zip = WindowsArchive();
        _tools.DownloadContent = zip;

        var (result, variables) = await _harness.RunAsync(new EnsureNodeRuntimeFunction(_tools, Pinned(zip)), _env);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Path.Combine(_harness.Root, "profile", ".aetheus", $"node-v{PinnedNodeRuntime.Version}-win-x64", "node.exe"), variables["NODE"]);
    }

    [Fact]
    public async Task WindowsZipWithAnotherDigest_IsNeverExtracted()
    {
        _tools.IsWindowsX64 = true;
        _tools.DownloadContent = WindowsArchive();

        var (result, variables) = await _harness.RunAsync(new EnsureNodeRuntimeFunction(_tools, Pinned(Encoding.UTF8.GetBytes("other"))), _env);

        Assert.Contains("does not match its pinned SHA-256", result.FailureReason, StringComparison.Ordinal);
        Assert.Empty(variables);
        Assert.False(Directory.Exists(Path.Combine(_harness.Root, "home", ".aetheus", $"node-v{PinnedNodeRuntime.Version}-win-x64")));
    }

    private static PinnedDownload Pinned(byte[] bytes) =>
        new(new Uri("https://example.invalid/node.zip"), Convert.ToHexStringLower(SHA256.HashData(bytes)));

    /// <summary>The layout of the official zip: one top directory holding node.exe and npm.cmd. The entries carry
    /// the Unix mode 0755 so the extracted node.exe is executable when this suite runs in the Linux test container
    /// (on Windows the mode is ignored and every existing file counts as executable).</summary>
    private static byte[] WindowsArchive()
    {
        using var buffer = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in new[] { "node.exe", "npm.cmd" })
            {
                var entry = zip.CreateEntry($"node-v{PinnedNodeRuntime.Version}-win-x64/{name}");
                entry.ExternalAttributes = 0b111_101_101 << 16;
                using var writer = new StreamWriter(entry.Open());
                writer.Write(name);
            }
        }
        return buffer.ToArray();
    }
}
