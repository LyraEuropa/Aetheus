// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// D16-19: runs the port functions of <c>launch-windows.ps1 -w</c> (<c>scripts/ylaunch-worktree-ports.ps1</c>) in PowerShell against
/// a throw-away git repository with real worktrees under this test's own temporary directory (no port is bound, no
/// launcher is started): the triplet of a worktree must skip every port a sibling worktree already wrote into its own
/// <c>.ylaunch.local</c>, and two worktrees that run <c>-w</c> at the same moment must not be handed the same triplet.
/// </summary>
public sealed class YlaunchWorktreePortsTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "ylaunch-ports-" + Guid.NewGuid().ToString("N"));
    private string Main => Path.Combine(_temp, "main");

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ATriplet_SkipsThePortsAlreadyWrittenBySiblingWorktrees_EvenWhenNothingIsListening()
    {
        await CreateRepositoryWithWorktreesAsync("wt-a", "wt-b", "wt-c");
        WritePorts(Main, 5302, 5303, 5402);
        WritePorts(Path.Combine(_temp, "wt-a"), 5304, 5305, 5403);
        WritePorts(Path.Combine(_temp, "wt-b"), 5306, 5307, 5404);

        var output = await RunAssignAsync("wt-c");

        Assert.Contains("PICKED: 5308/5309/5405", output, StringComparison.Ordinal);
        var written = await File.ReadAllTextAsync(Path.Combine(_temp, "wt-c", ".ylaunch.local"), TestContext.Current.CancellationToken);
        Assert.Contains("BACK_HTTPS_PORT=5308", written, StringComparison.Ordinal);
        Assert.Contains("BACK_HTTP_PORT=5309", written, StringComparison.Ordinal);
        Assert.Contains("FRONT_PORT=5405", written, StringComparison.Ordinal);
        Assert.Contains("WORKTREE=wt-c", written, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ARerun_RenewsItsOwnPorts_KeepsItsLabel_AndNeverTakesTheDefaults()
    {
        await CreateRepositoryWithWorktreesAsync("wt-a");
        var own = Path.Combine(_temp, "wt-a");
        await File.WriteAllTextAsync(Path.Combine(own, ".ylaunch.local"),
            "BACK_HTTPS_PORT=5302\nBACK_HTTP_PORT=5303\nFRONT_PORT=5402\nLABEL=my-tag\nWORKTREE=wt-a\n",
            TestContext.Current.CancellationToken);

        var output = await RunAssignAsync("wt-a");

        Assert.Contains("PICKED: 5304/5305/5403", output, StringComparison.Ordinal);
        Assert.Contains("RENEWED: True", output, StringComparison.Ordinal);
        var written = await File.ReadAllTextAsync(Path.Combine(own, ".ylaunch.local"), TestContext.Current.CancellationToken);
        Assert.Contains("LABEL=my-tag", written, StringComparison.Ordinal);
        Assert.DoesNotContain("=5301", written, StringComparison.Ordinal);
        Assert.DoesNotContain("=5401", written, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TwoWorktreesAssigningAtTheSameMoment_GetDifferentTriplets()
    {
        await CreateRepositoryWithWorktreesAsync("wt-a", "wt-b");
        var mutexName = @"Local\Aetheus.Ylaunch.WorktreePorts.Test." + Guid.NewGuid().ToString("N");

        // The free-port probe of each run takes 300 ms per port, so without the lock both runs would read the
        // other's (still absent) file before either wrote its own.
        var both = await Task.WhenAll(
            RunAssignAsync("wt-a", mutexName, slowProbe: true),
            RunAssignAsync("wt-b", mutexName, slowProbe: true));

        var first = PickedLine(both[0]);
        var second = PickedLine(both[1]);
        Assert.NotEqual(first, second);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AnUnreadableSiblingPortsFile_MakesTheAssignmentFailLoudly()
    {
        await CreateRepositoryWithWorktreesAsync("wt-a", "wt-b");
        // A directory named .ylaunch.local exists but cannot be read as a file.
        Directory.CreateDirectory(Path.Combine(_temp, "wt-a", ".ylaunch.local"));

        var (exitCode, output) = await RunAssignRawAsync("wt-b");

        Assert.NotEqual(0, exitCode);
        Assert.Contains(".ylaunch.local", output, StringComparison.Ordinal);
        Assert.DoesNotContain("PICKED:", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task WhenGitCannotListTheWorktrees_ASiblingsNotReservedWarningIsWritten_AndATripletIsStillPicked()
    {
        // A plain directory outside any repository: `git worktree list` fails.
        var plain = Path.Combine(_temp, "plain");
        Directory.CreateDirectory(plain);

        var (exitCode, output) = await RunAssignRawAsync("plain");

        Assert.Equal(0, exitCode);
        Assert.Contains("sibling worktree ports are not reserved", output, StringComparison.Ordinal);
        Assert.Contains("PICKED: 5302/5303/5402", output, StringComparison.Ordinal);
    }

    private static string PickedLine(string output)
        => output.Split('\n').Single(line => line.StartsWith("PICKED: ", StringComparison.Ordinal)).Trim();

    private async Task<string> RunAssignAsync(string worktree, string? mutexName = null, bool slowProbe = false)
    {
        var (exitCode, output) = await RunAssignRawAsync(worktree, mutexName, slowProbe);
        Assert.True(exitCode == 0, $"pwsh exit code {exitCode}:\n{output}");
        return output;
    }

    private async Task<(int ExitCode, string Output)> RunAssignRawAsync(string worktree, string? mutexName = null, bool slowProbe = false)
    {
        var root = FindRepositoryRoot();
        var helper = Path.Combine(root, "scripts", "ylaunch-worktree-ports.ps1");
        var path = Path.Combine(_temp, worktree);
        var probe = slowProbe ? "Start-Sleep -Milliseconds 300; $true" : "$true";
        var mutex = mutexName is null ? string.Empty : $"-MutexName '{mutexName}'";
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{helper}}'
            $picked = Set-WorktreePortsFile -Root '{{path}}' -PortsFile '{{Path.Combine(path, ".ylaunch.local")}}' -IsFree { param($p) {{probe}} } {{mutex}}
            "PICKED: $($picked.Https)/$($picked.Http)/$($picked.Front)"
            "RENEWED: $($picked.Renewed)"
            """;
        return await RunPwshRawAsync(script);
    }

    private static void WritePorts(string directory, int https, int http, int front)
        => File.WriteAllText(Path.Combine(directory, ".ylaunch.local"),
            $"BACK_HTTPS_PORT={https}\nBACK_HTTP_PORT={http}\nFRONT_PORT={front}\nWORKTREE={Path.GetFileName(directory)}\n");

    private async Task CreateRepositoryWithWorktreesAsync(params string[] worktrees)
    {
        Directory.CreateDirectory(Main);
        await GitAsync(Main, "init", "-q", "-b", "main");
        await GitAsync(Main, "-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false",
            "commit", "-q", "--allow-empty", "-m", "init");
        foreach (var worktree in worktrees)
            await GitAsync(Main, "worktree", "add", "-q", Path.Combine(_temp, worktree), "-b", "wt/" + worktree);
    }

    private static async Task GitAsync(string directory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed ({process.ExitCode}): {await output}{await error}");
    }

    private static async Task<(int ExitCode, string Output)> RunPwshRawAsync(string script)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        return (process.ExitCode, output);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "global.json")))
            directory = directory.Parent;
        Assert.True(directory is not null, "No global.json found above the test binaries.");
        return directory!.FullName;
    }

    public void Dispose() => TestDirectories.Delete(_temp);
}
