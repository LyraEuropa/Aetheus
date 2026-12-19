// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Runs the generated Windows prepare script with the real git against a local repository, under a git
/// configuration that asks for CRLF (<c>core.autocrlf=true</c>, the Git for Windows default). The workspace
/// must still hold the commit's LF bytes: a Windows CI seals that workspace as the exact source a Linux
/// QA then tests (T1, portfolio QA 4659 failed on CRLF files).
/// </summary>
public sealed class PipelineWindowsCloneLineEndingTests : IDisposable
{
    private const string Content = "{\n  \"groups\": []\n}\n";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aetheus-eol-" + Guid.NewGuid().ToString("N"));

    [PlatformTheory("windows")]
    [InlineData(true)]
    [InlineData(false)]
    [SupportedOSPlatform("windows")]
    public async Task Prepare_KeepsTheCommitLineEndings_WhenGitAsksForCrlf(bool pinned)
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        var globalConfig = Path.Combine(_root, "gitconfig");
        await File.WriteAllTextAsync(globalConfig, "[core]\n\tautocrlf = true\n", TestContext.Current.CancellationToken);
        await GitAsync(source, globalConfig, "init", "--initial-branch=main");
        await File.WriteAllTextAsync(Path.Combine(source, "content.json"), Content, TestContext.Current.CancellationToken);
        await GitAsync(source, globalConfig, "-c", "core.autocrlf=false", "add", "content.json");
        await GitAsync(source, globalConfig, "-c", "user.name=test", "-c", "user.email=test@example.invalid", "commit", "-m", "content");
        var sha = (await GitAsync(source, globalConfig, "rev-parse", "HEAD")).Trim();

        var workspace = Path.Combine(_root, "ws");
        var (exitCode, output) = await RunPrepareAsync(workspace, globalConfig,
            "file:///" + source.Replace('\\', '/'), pinned ? sha : null);

        Assert.True(exitCode == 0, output);
        var actual = await File.ReadAllTextAsync(Path.Combine(workspace, "content.json"), TestContext.Current.CancellationToken);
        Assert.Equal(Content, actual);
    }

    private static async Task<string> GitAsync(string directory, string globalConfig, params string[] arguments)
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
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = globalConfig;
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {await stderr}");
        return await stdout;
    }

    private static async Task<(int ExitCode, string Output)> RunPrepareAsync(
        string workspace, string globalConfig, string repositoryUrl, string? sourceVersion)
    {
        var script = PipelineCommandBuilder.BuildWindowsCloneCommand(workspace);
        var startInfo = new ProcessStartInfo(ResolvePowerShell())
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", script })
            startInfo.ArgumentList.Add(argument);
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = globalConfig;
        startInfo.Environment["REPOSITORY_URL"] = repositoryUrl;
        startInfo.Environment["DEFAULT_BRANCH"] = "main";
        if (sourceVersion is null) startInfo.Environment.Remove("BUILD_SOURCEVERSION");
        else startInfo.Environment["BUILD_SOURCEVERSION"] = sourceVersion;

        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, await stdout + await stderr);
    }

    // Same preference as the agent's WindowsShellExecutor: pwsh when installed, Windows PowerShell otherwise.
    private static string ResolvePowerShell() =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, "pwsh.exe")))
            ? "pwsh"
            : "powershell";

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // git marks its object files read-only; clear the flag so the temporary tree can be removed.
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }
}
