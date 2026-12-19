// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Lot L16 (request from Ats): the generic CI runs a repository's Node built-in tests (<c>*.test.js</c>,
/// <c>*.test.cjs</c>, <c>*.test.mjs</c> under <c>tests/</c>, <c>node_modules</c> excluded) by convention, in its own
/// stage outside <c>APPLICATION_CI_COMMANDS</c>. The detection and run steps are the template's own shell, run by a
/// real POSIX shell in a scratch workspace; only <c>node</c> is a stand-in that records its arguments.
/// </summary>
public sealed class CiDefaultNodeTestsTests
{
    private const string Template = "generic/application-ci.yaml";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoNodeTestFile_DetectsNothing_AndNodeIsNotCalled(bool windowsTwin)
    {
        var run = await RunAsync(["tests/Demo.Tests/UnitTest1.cs", "tests/js/node_modules/dep/x.test.js", "src/app.test.js"], nodeExit: 0, withNode: true, windowsTwin);

        Assert.Contains("##aetheus[setvariable name=APPLICATION_NODE_TESTS_NEEDED]false", run.Detect.Output, StringComparison.Ordinal);
        Assert.Equal(0, run.Run.ExitCode);
        Assert.Null(run.NodeArguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeTestFiles_AreDetected_AndNodeRunsThemWithTest(bool windowsTwin)
    {
        var run = await RunAsync(["tests/js/aetheus-analytics-bootstrap.test.cjs", "tests/js/deep/a.test.mjs", "tests/b.test.js"], nodeExit: 0, withNode: true, windowsTwin);

        Assert.Contains("##aetheus[setvariable name=APPLICATION_NODE_TESTS_NEEDED]true", run.Detect.Output, StringComparison.Ordinal);
        Assert.Equal(0, run.Run.ExitCode);
        Assert.Equal(
            "--test tests/b.test.js tests/js/aetheus-analytics-bootstrap.test.cjs tests/js/deep/a.test.mjs",
            run.NodeArguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingNodeTests_FailTheStep_WithNodesExitCode(bool windowsTwin)
    {
        var run = await RunAsync(["tests/js/a.test.cjs"], nodeExit: 3, withNode: true, windowsTwin);

        Assert.Equal(3, run.Run.ExitCode);
        Assert.Equal("--test tests/js/a.test.cjs", run.NodeArguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeTestFiles_WithoutNode_FailClearly_NamingTheFiles(bool windowsTwin)
    {
        var run = await RunAsync(["tests/js/a.test.cjs"], nodeExit: 0, withNode: false, windowsTwin);

        Assert.Equal(1, run.Run.ExitCode);
        Assert.Contains("no Node.js was resolved", run.Run.Errors, StringComparison.Ordinal);
        Assert.Contains("tests/js/a.test.cjs", run.Run.Errors, StringComparison.Ordinal);
        Assert.Null(run.NodeArguments);
    }

    private static string StepShell(string stepName) =>
        YamlParsingHelper.FlattenJobs(YamlParsingHelper.Deserializer
                .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource(Template))!)
            .SelectMany(stage => stage.Steps)
            .Single(step => step.Name == stepName).Shell!;

    /// <summary>O-16 (ADR-064): a "(Windows)" twin hands Git for Windows' bash the POSIX text between its
    /// <c>@'</c> and <c>'@</c> lines; that text is what runs, on either host.</summary>
    private static string StepBash(string stepName, bool windowsTwin)
    {
        if (!windowsTwin)
            return StepShell(stepName);
        var lines = StepShell(stepName + " (Windows)").Split('\n');
        var start = Array.FindIndex(lines, line => line.TrimEnd().EndsWith("@'", StringComparison.Ordinal)) + 1;
        var end = Array.FindIndex(lines, start, line => line.StartsWith("'@", StringComparison.Ordinal));
        Assert.True(start > 0 && end > start, $"'{stepName} (Windows)' holds no bash text.");
        return string.Join('\n', lines[start..end]);
    }

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    private static async Task<(ShellRun Detect, ShellRun Run, string? NodeArguments)> RunAsync(
        string[] files, int nodeExit, bool withNode, bool windowsTwin)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("ci-node-tests-").FullName;
        var tools = Directory.CreateTempSubdirectory("ci-node-tests-tools-").FullName;
        try
        {
            foreach (var file in files)
            {
                var path = Path.Combine(root, file);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, "// test\n", ct);
            }

            var record = Path.Combine(tools, "node-args.txt");
            var fakeNode = Path.Combine(tools, "fake-node");
            const string fakeScript = """
                #!/bin/sh
                printf '%s' "$*" > "$FAKE_NODE_RECORD"
                exit "$FAKE_NODE_EXIT"
                """;
            await File.WriteAllTextAsync(fakeNode, fakeScript.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeNode, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var environment = new Dictionary<string, string>
            {
                ["FAKE_NODE_RECORD"] = ToShellPath(record),
                ["FAKE_NODE_EXIT"] = nodeExit.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
            if (withNode)
                environment["NODE"] = ToShellPath(fakeNode);

            var detect = await RunShellAsync(StepBash("Find Node tests", windowsTwin), root, environment, ct);
            var run = await RunShellAsync(StepBash("Run the Node built-in tests", windowsTwin), root, environment, ct);
            var arguments = File.Exists(record) ? await File.ReadAllTextAsync(record, ct) : null;
            return (detect, run, arguments);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }

    private static async Task<ShellRun> RunShellAsync(
        string shell, string root, Dictionary<string, string> environment, CancellationToken ct)
    {
        var bash = ExecutableLocator.Require(
            "bash", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash");
        var startInfo = new ProcessStartInfo(bash)
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-eu");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(shell);
        startInfo.Environment.Remove("NODE");
        foreach (var (name, value) in environment)
            startInfo.Environment[name] = value;
        using var process = Process.Start(startInfo)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
        var standardError = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return new ShellRun(process.ExitCode, await standardOutput, await standardError);
    }

    private sealed record ShellRun(int ExitCode, string Output, string Errors);
}
