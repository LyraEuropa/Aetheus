// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-72, same contract as <see cref="QaDefaultFailedTestRecapTests"/> for the two other generic templates
/// that run <c>dotnet test</c> (CI and quality): a failed test is repeated at the end of the step, name and
/// message, each line marked ERROR.
/// PIPE-28: a named failed test is a result, so the commands exit 0 and publish the gate status; a failure that names no
/// test (a build that does not compile, a crashed runner) keeps the runner's exit code. The shell is the real one (the
/// template's own default text run by <c>sh -eu -c</c> in a workspace holding a solution); only <c>dotnet</c> is a
/// stand-in that prints what a real runner printed, and, for the quality template, answers the few other
/// commands it calls (tool install, sln list, msbuild) and stands for <c>dotnet-coverage</c> by running the
/// command it is given.
/// </summary>
public sealed class CiAndQualityDefaultFailedTestRecapTests
{
    public static TheoryData<string, string> Templates => new()
    {
        { "generic/application-ci.yaml", "APPLICATION_CI_COMMANDS" },
        { "generic/application-quality.yaml", "APPLICATION_QUALITY_COMMANDS" }
    };

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task FailedMtpTest_IsRepeatedAtTheEnd_WithItsNameAndMessage_AndTheRunGoesOn(string template, string variable)
    {
        var run = await RunDefaultAsync(template, variable, QaDefaultFailedTestRecapTests.MtpGlobalJson, QaDefaultFailedTestRecapTests.MtpFailure, exitCode: 2);

        AssertGoesOnGradedF(run);
        Assert.Contains("Test run summary: Failed!", run.Output, StringComparison.Ordinal);
        Assert.Equal(
            [
                "ERROR The tests that failed (repeated from the run above):",
                "ERROR failed MiniTests.ThisOneFails_WithAName (119ms)",
                "ERROR   Assert.Equal() Failure: Strings differ",
                "ERROR              ↓ (pos 0)",
                "ERROR   Expected: \"expected\"",
                "ERROR   Actual:   \"actual\"",
                "ERROR              ↑ (pos 0)"
            ],
            ErrorLines(run.Errors).Where(line => !line.Contains("graded F", StringComparison.Ordinal)));
        Assert.Equal(["MiniTests.ThisOneFails_WithAName"], run.FailedTests);
    }

    /// <summary>PIPE-28: what is no test result still fails the step with its own code: a build that does not compile, a run
    /// that names no failed test, an aborted session (its code is not 2), a crashed VSTest host, a VSTest code other than 1.</summary>
    [Theory]
    [InlineData("generic/application-ci.yaml", "APPLICATION_CI_COMMANDS")]
    [InlineData("generic/application-quality.yaml", "APPLICATION_QUALITY_COMMANDS")]
    public async Task PIPE28_WhatIsNoTestResult_StillFailsTheStep(string template, string variable)
    {
        var mtp = QaDefaultFailedTestRecapTests.MtpGlobalJson;
        var broken = await RunDefaultAsync(template, variable, mtp, "Test run summary: Passed!\n", exitCode: 0, buildExitCode: 1);
        var unnamed = await RunDefaultAsync(template, variable, mtp, "error CS1002: ; expected\n", exitCode: 2);
        var aborted = await RunDefaultAsync(template, variable, mtp, QaDefaultFailedTestRecapTests.MtpFailure, exitCode: 3);
        var crashed = await RunDefaultAsync(
            template, variable, QaDefaultFailedTestRecapTests.NoRunnerGlobalJson,
            QaDefaultFailedTestRecapTests.VsTestFailure + "\nThe active test run was aborted. Reason: Test host process crashed\n", exitCode: 1);

        var killed = await RunDefaultAsync(
            template, variable, QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, QaDefaultFailedTestRecapTests.VsTestFailure, exitCode: 137);

        Assert.Equal([1, 2, 3, 1, 137], new[] { broken.ExitCode, unnamed.ExitCode, aborted.ExitCode, crashed.ExitCode, killed.ExitCode });
        Assert.All(new[] { broken, unnamed, aborted, crashed, killed }, run =>
        {
            Assert.DoesNotContain("UNIT_TEST_GATE_STATUS", run.Output, StringComparison.Ordinal);
            Assert.Empty(run.FailedTests);
        });
    }

    /// <summary>PIPE-28: the failed tests are sealed in the payload, and their project is not in the list of the passed ones.</summary>
    [Fact]
    public async Task PIPE28_TheCiPayload_CarriesTheFailedTests_AndNeverCallsTheirProjectPassed()
    {
        var run = await RunDefaultAsync(
            "generic/application-ci.yaml", "APPLICATION_CI_COMMANDS",
            QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, QaDefaultFailedTestRecapTests.VsTestFailureBesideEfCoreLog, exitCode: 1);

        AssertGoesOnGradedF(run);
        Assert.Equal(["MiniTests.Theory_Fails(x: 1, y: \"a b\")", "MiniTests.ThisOneFails_WithAName"], run.FailedTests);
        Assert.Contains("test-evidence/failed-tests.txt", run.Evidence);
        Assert.DoesNotContain("test-evidence/tested-projects.txt", run.Evidence);
    }

    private static void AssertGoesOnGradedF(DefaultRun run)
    {
        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("##aetheus[setvariable name=UNIT_TEST_GATE_STATUS]1", run.Output, StringComparison.Ordinal);
        Assert.Contains("graded F", run.Errors, StringComparison.Ordinal);
    }

    private sealed record DefaultRun(int ExitCode, string Output, string Errors, string[] FailedTests, string[] Evidence);

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task FailedVsTestTest_IsRepeatedAtTheEnd_WithItsNameAndMessage(string template, string variable)
    {
        var run = await RunDefaultAsync(template, variable, QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, QaDefaultFailedTestRecapTests.VsTestFailure, exitCode: 1);

        AssertGoesOnGradedF(run);
        var recap = ErrorLines(run.Errors);
        Assert.Contains("ERROR   Failed MiniTests.ThisOneFails_WithAName [100 ms]", recap);
        Assert.Contains("ERROR Expected: \"expected\"", recap);
        Assert.DoesNotContain(recap, line => line.Contains("at MiniTests", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task EfCoreFailedLogLine_IsNoFailedTest_AndTheRealVsTestFailuresAreRepeated(string template, string variable)
    {
        var run = await RunDefaultAsync(
            template, variable, QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, QaDefaultFailedTestRecapTests.VsTestFailureBesideEfCoreLog, exitCode: 1);

        AssertGoesOnGradedF(run);
        Assert.Equal(
            QaDefaultFailedTestRecapTests.VsTestFailureBesideEfCoreLogRecap,
            ErrorLines(run.Errors).Where(line => !line.Contains("graded F", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task EfCoreFailedLogLine_IsNotExtracted_TheCiDefaultRerunsTheRealFailedTestsByName()
    {
        var run = await RunDefaultAsync(
            "generic/application-ci.yaml", "APPLICATION_CI_COMMANDS",
            QaDefaultFailedTestRecapTests.NoRunnerGlobalJson, QaDefaultFailedTestRecapTests.VsTestFailureBesideEfCoreLog, exitCode: 1);

        AssertGoesOnGradedF(run);
        Assert.DoesNotContain("not rerun", run.Errors, StringComparison.Ordinal);
        Assert.Contains("rerunning its 2 failed test(s) once:", run.Output, StringComparison.Ordinal);
        Assert.Equal(["MiniTests.Theory_Fails", "MiniTests.ThisOneFails_WithAName"], QaDefaultFailedTestRecapTests.RerunNames(run.Output));
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public async Task PassingRun_RepeatsNothing_AndSucceeds(string template, string variable)
    {
        var run = await RunDefaultAsync(
            template, variable, QaDefaultFailedTestRecapTests.MtpGlobalJson, "Test run summary: Passed!\n  total: 2\n", exitCode: 0);

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(ErrorLines(run.Errors));
    }

    private static string[] ErrorLines(string errors) =>
        [.. errors.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("ERROR ", StringComparison.Ordinal))];

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    private static async Task<DefaultRun> RunDefaultAsync(
        string template, string variable, string globalJson, string testOutput, int exitCode, int buildExitCode = 0)
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource(template))!
            .Variables[variable];
        var root = Directory.CreateTempSubdirectory("ci-quality-recap-").FullName;
        var tools = Directory.CreateTempSubdirectory("ci-quality-recap-tools-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.sln"), "Microsoft Visual Studio Solution File\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "global.json"), globalJson, ct);
            Directory.CreateDirectory(Path.Combine(root, "Demo.Tests"));
            await File.WriteAllTextAsync(
                Path.Combine(root, "Demo.Tests", "Demo.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /><PackageReference Include=\"xunit\" /></ItemGroup></Project>", ct);
            Directory.CreateDirectory(Path.Combine(root, "Demo"));
            await File.WriteAllTextAsync(
                Path.Combine(root, "Demo", "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />", ct);

            // The stand-ins live outside the workspace (the CI default archives it).
            var fakeDotnet = Path.Combine(tools, "fake-dotnet");
            const string fakeScript = """
                #!/bin/sh
                case "$1" in
                  test) cat "$FAKE_TEST_OUTPUT"; exit "$FAKE_TEST_EXIT" ;;
                  build) exit "$FAKE_BUILD_EXIT" ;;
                  sln) printf 'Project(s)\n----------\nDemo/Demo.csproj\n' ;;
                  msbuild) printf '{"Properties":{"AssemblyName":"Demo"}}\n' ;;
                  tool)
                    while test "$#" -gt 0; do
                      if test "$1" = "--tool-path"; then TOOL_PATH="$2"; fi
                      shift
                    done
                    mkdir -p "$TOOL_PATH"
                    printf '#!/bin/sh\nwhile test "$#" -gt 0 && test "$1" != "$DOTNET"; do if test "$1" = "--output"; then echo "<coverage />" > "$2"; fi; shift; done\nexec "$@"\n' > "$TOOL_PATH/dotnet-coverage"
                    chmod +x "$TOOL_PATH/dotnet-coverage" ;;
                  *) exit 0 ;;
                esac
                """;
            await File.WriteAllTextAsync(fakeDotnet, fakeScript.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeDotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var outputFile = Path.Combine(tools, "fake-test-output.txt");
            await File.WriteAllTextAsync(outputFile, testOutput.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);

            // The commands run from a file, as the agent's step does: Git's bash.exe launcher cuts a command line at 8191
            // characters, and the defaults have outgrown it (D18-wc18).
            var commandsFile = Path.Combine(tools, "commands.sh");
            await File.WriteAllTextAsync(commandsFile, commands.ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);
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
            startInfo.ArgumentList.Add(ToShellPath(commandsFile));
            startInfo.Environment["DOTNET"] = ToShellPath(fakeDotnet);
            startInfo.Environment["FAKE_TEST_OUTPUT"] = ToShellPath(outputFile);
            startInfo.Environment["FAKE_TEST_EXIT"] = exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            startInfo.Environment["FAKE_BUILD_EXIT"] = buildExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            var failedList = Path.Combine(root, ".pipeline-test-results", "failed-tests.txt");
            var evidence = Path.Combine(root, ".pipeline-artifacts");
            return new DefaultRun(
                process.ExitCode, await standardOutput, await standardError,
                File.Exists(failedList) ? await File.ReadAllLinesAsync(failedList, ct) : [],
                Directory.Exists(evidence)
                    ? [.. Directory.EnumerateFiles(evidence, "*", SearchOption.AllDirectories)
                        .Select(file => Path.GetRelativePath(evidence, file).Replace('\\', '/'))]
                    : []);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }
}
