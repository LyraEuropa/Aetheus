// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// CI2 (Pronoia, D21-CI-DOCKER): a project whose tests need Docker says so with <c>APPLICATION_TESTS_REQUIRE_DOCKER</c>, and
/// its CI fails before the build when the agent has none, instead of running the tests that skip themselves without it. The
/// template is resolved by the real <see cref="PipelineTemplateResolver"/> and the commands are its own text run by the real
/// bash; <c>docker</c> is a stand-in that answers or fails as the test says, so no real engine is exercised here.
/// </summary>
public sealed class CiTestsRequireDockerTests
{
    private const string Stage = "Docker for the tests";
    private const string Linux = "Check Docker for the tests";
    private const string Variable = "APPLICATION_TESTS_REQUIRE_DOCKER";

    [Fact]
    public async Task ByDefault_TheStageIsSkipped_SoEveryExistingPipelineRunsAsBefore()
    {
        var (stages, variables) = await ResolveAsync(null);

        Assert.Equal("false", variables[Variable]);
        Assert.False(ShippedTemplateResolution.Met(Assert.Single(stages, stage => stage.Name == Stage).Condition, variables));
    }

    [Fact]
    public async Task WhenRequired_AnAgentWithDockerIsDemanded_AndTheBuildWaitsForTheCheck()
    {
        var (stages, variables) = await ResolveAsync("true");

        var stage = Assert.Single(stages, candidate => candidate.Name == Stage);
        Assert.True(ShippedTemplateResolution.Met(stage.Condition, variables));
        Assert.Equal(["docker"], stage.Demands);
        Assert.Equal("linux", stage.Os);
        Assert.Contains(Stage, Assert.Single(stages, candidate => candidate.Name == "Build").DependsOn);
    }

    /// <summary>The "(Windows)" twin holds the same commands, indented the same, for Git's bash.</summary>
    [Fact]
    public async Task TheWindowsTwin_RunsTheSameCommands()
    {
        var (stages, _) = await ResolveAsync("true");
        var steps = Assert.Single(stages, stage => stage.Name == Stage).Steps;

        var linux = Assert.Single(steps, step => step.Name == Linux).Shell!.ReplaceLineEndings("\n").Trim();
        var windows = Assert.Single(steps, step => step.Name == Linux + " (Windows)").Shell!.ReplaceLineEndings("\n");

        Assert.Contains("@'\n" + linux + "\n'@", windows, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true", "echo linux", true, "")]
    [InlineData("true", "echo 'Cannot connect to the Docker daemon' >&2; exit 1", false, "no Docker engine answers")]
    [InlineData("true", "echo windows", false, "runs windows containers")]
    [InlineData("true", null, false, "Docker is not installed")]
    [InlineData("yes", "echo linux", false, "must be true or false")]
    public async Task TheCheck_PassesOnALinuxEngineOnly_AndSaysWhyItFails(string required, string? docker, bool passes, string reason)
    {
        var (stages, _) = await ResolveAsync(required);
        var commands = Assert.Single(Assert.Single(stages, stage => stage.Name == Stage).Steps, step => step.Name == Linux).Shell!;

        var (exitCode, errors) = await RunAsync(commands, required, docker);

        Assert.True(passes == (exitCode == 0), errors);
        Assert.Contains(reason, errors, StringComparison.Ordinal);
    }

    private static async Task<(List<PipelineStageDefinition> Stages, Dictionary<string, string> Variables)> ResolveAsync(string? required)
    {
        var pipeline = $"""
            name: demo-ci
            extends: application-ci@1
            trigger: manual
            variables:
              APPLICATION_PREFIX: "demo"
            {(required is null ? string.Empty : $"  {Variable}: \"{required}\"")}
            stages: []
            """;
        var definition = await ShippedTemplateResolution.ResolveAsync(
            "application-ci", "generic/application-ci.yaml", pipeline, new Dictionary<string, string> { ["agentOs"] = "linux" });
        return (YamlParsingHelper.FlattenJobs(definition), definition.Variables);
    }

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    /// <summary>Runs the commands with a PATH that holds only the stand-in, so the machine's own Docker is never asked.</summary>
    private static async Task<(int ExitCode, string Errors)> RunAsync(string commands, string required, string? docker)
    {
        var ct = TestContext.Current.CancellationToken;
        var tools = Directory.CreateTempSubdirectory("ci-docker-").FullName;
        try
        {
            if (docker is not null)
            {
                var path = Path.Combine(tools, "docker");
                await File.WriteAllTextAsync(path, $"#!/bin/sh\n{docker}\n", new UTF8Encoding(false), ct);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var bash = ExecutableLocator.Require(
                "bash", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash");
            var startInfo = new ProcessStartInfo(bash)
            {
                WorkingDirectory = tools,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add($"PATH='{ToShellPath(tools)}'\n" + commands.ReplaceLineEndings("\n"));
            startInfo.Environment[Variable] = required;
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            await output;
            return (process.ExitCode, await errors);
        }
        finally
        {
            Directory.Delete(tools, recursive: true);
        }
    }
}
