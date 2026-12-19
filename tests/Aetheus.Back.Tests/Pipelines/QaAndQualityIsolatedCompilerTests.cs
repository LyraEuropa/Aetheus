// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Wordmorrow QA run 4041 (2026-11-25): the project's QA commands built on the agent through the shared compiler server
/// (VBCSCompiler) and reused MSBuild nodes, which outlive a run and serve every project, and failed on valid Razor markup
/// (RZ1021, RZ9981, RZ1034) that CI had built clean. These tests run the project-commands steps of the generic QA and quality
/// templates on a real POSIX shell, with commands that print their own environment, and prove that every build they start
/// is told to compile in its own processes. Nothing asserts on the YAML text itself.
/// </summary>
public sealed class QaAndQualityIsolatedCompilerTests
{
    private const string Probe = "printf '%s|%s|%s' \"${UseSharedCompilation-unset}\" \"${MSBUILDDISABLENODEREUSE-unset}\" \"${DOTNET_CLI_USE_MSBUILD_SERVER-unset}\" > seen.txt";

    [Fact]
    public async Task TheQaCommands_BuildInTheirOwnCompilerProcesses()
    {
        // The engine replaces its own $(NAME) macros before the shell sees the text.
        var shell = StepShell("generic/application-qa.yaml", "Run project QA commands")
            .Replace("$(APPLICATION_ROLLBACK_ENABLED)", "false", StringComparison.Ordinal)
            .Replace("$(APPLICATION_PERFORMANCE_ENABLED)", "false", StringComparison.Ordinal);
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["APPLICATION_QA_COMMANDS"] = Probe,
            ["DB_PASSWORD"] = "x",
            ["JWT_KEY"] = "x",
            ["ENCRYPTION_KEY"] = "x",
            ["ENCRYPTION_SALT"] = "x",
            ["SMOKE_ADMIN_PASSWORD"] = "x",
            // What an agent that last built with the shared server would hand down: the step must override it.
            ["UseSharedCompilation"] = "true"
        };

        var seen = await RunAndReadAsync(shell, environment);

        Assert.Equal("false|1|0", seen);
    }

    [Fact]
    public async Task TheQualityCommands_BuildInTheirOwnCompilerProcesses()
    {
        var shell = StepShell("generic/application-quality.yaml", "Run project quality commands");
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["APPLICATION_QUALITY_COMMANDS"] = Probe,
            ["MSBUILDDISABLENODEREUSE"] = "0"
        };

        var seen = await RunAndReadAsync(shell, environment);

        Assert.Equal("false|1|0", seen);
    }

    private static string StepShell(string template, string name)
    {
        var definition = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource(template))!;
        return YamlParsingHelper.FlattenJobs(definition).SelectMany(stage => stage.Steps).Single(step => step.Name == name).Shell!;
    }

    private static async Task<string> RunAndReadAsync(string script, Dictionary<string, string> environment)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("qa-compiler-").FullName;
        try
        {
            var shell = ExecutableLocator.Require("sh", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\sh.exe" : "/bin/sh");
            // The step text goes through a file: a Windows command line cannot carry its quotes and line breaks faithfully.
            await File.WriteAllTextAsync(Path.Combine(root, ".step.sh"), script.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
            var startInfo = new ProcessStartInfo(shell)
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add(".step.sh");
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            Assert.True(process.ExitCode == 0, $"Exit code {process.ExitCode}. Output: {await output} Errors: {await errors}");
            return await File.ReadAllTextAsync(Path.Combine(root, "seen.txt"), ct);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
