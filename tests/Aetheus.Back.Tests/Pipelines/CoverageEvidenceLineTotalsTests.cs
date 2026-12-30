// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// LE packages, quality runs 5415, 5417 and 5419 (2026-12-17): the CI on the Windows agent sealed, as its test evidence,
/// a coverage report without line totals, the one dotnet-coverage writes when none of the measured modules was loaded
/// ("No code coverage data available. Profiler was not initialized."); the quality reused it as is and the coverage
/// publication refused it ("Coverage report is empty, malformed or has invalid line totals"). The quality default now
/// reuses CI coverage only with valid line totals, else runs the tests under coverage itself. The shell is the real one
/// (the template's own default text run by <c>bash -eu</c> from a file); <c>dotnet</c> and <c>dotnet-coverage</c> are
/// stand-ins: the latter writes the report the test hands it on <c>collect</c> and keeps the last input on
/// <c>merge</c>, so the line totals are the test's.
/// </summary>
public sealed class CoverageEvidenceLineTotalsTests
{
    /// <summary>The report dotnet-coverage 18.12.0 writes when no measured module was loaded (observed on LyraEuropa.Mail).</summary>
    private const string ReportWithoutTotals = """
        <?xml version="1.0" encoding="utf-8" standalone="yes"?>
        <coverage line-rate="1" branch-rate="1" complexity="1" version="1.9" timestamp="1797547866">
          <packages />
        </coverage>
        """;

    private const string ReportWithTotals = """
        <?xml version="1.0" encoding="utf-8" standalone="yes"?>
        <coverage line-rate="0.9152046783625731" branch-rate="0.9388646288209607" complexity="243" version="1.9" timestamp="1797547367" lines-covered="313" lines-valid="342" branches-covered="215" branches-valid="229">
          <packages />
        </coverage>
        """;

    [Fact]
    public async Task Quality_ReusesCiCoverageWithLineTotals_WithoutRunningTheTests()
    {
        var run = await RunQualityAsync(collected: ReportWithoutTotals, evidence: ReportWithTotals);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("the tests are not run again", run.Output, StringComparison.Ordinal);
        Assert.False(run.TestsRan);
        Assert.Contains("lines-valid=\"342\"", run.Published, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quality_RefusesCiCoverageWithoutLineTotals_AndMeasuresTheTestsItself()
    {
        var run = await RunQualityAsync(collected: ReportWithTotals, evidence: ReportWithoutTotals);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains(
            "WARNING: the coverage the CI measured has no valid line totals (lines-covered '', lines-valid '')", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("the tests are not run again", run.Output, StringComparison.Ordinal);
        Assert.True(run.TestsRan);
        Assert.Contains("lines-valid=\"342\"", run.Published, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quality_RefusesCiCoverageWithMoreCoveredThanValidLines()
    {
        var run = await RunQualityAsync(
            collected: ReportWithTotals,
            evidence: ReportWithTotals.Replace("lines-covered=\"313\"", "lines-covered=\"343\"", StringComparison.Ordinal));

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("(lines-covered '343', lines-valid '342')", run.Errors, StringComparison.Ordinal);
        Assert.True(run.TestsRan);
    }

    private sealed record Run(
        int ExitCode, string Output, string Errors, string? Published, bool TestsRan);

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    private static async Task WriteScriptAsync(string path, string text, CancellationToken ct)
    {
        await File.WriteAllTextAsync(path, text.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static async Task<Run> RunQualityAsync(string collected, string evidence)
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-quality.yaml"))!
            .Variables["APPLICATION_QUALITY_COMMANDS"];
        var root = Directory.CreateTempSubdirectory("coverage-evidence-").FullName;
        var tools = Directory.CreateTempSubdirectory("coverage-evidence-tools-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.sln"), "Microsoft Visual Studio Solution File\n", ct);
            await File.WriteAllTextAsync(
                Path.Combine(root, "global.json"), "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }\n", ct);
            Directory.CreateDirectory(Path.Combine(root, "Demo.Tests"));
            await File.WriteAllTextAsync(
                Path.Combine(root, "Demo.Tests", "Demo.Tests.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /><PackageReference Include=\"xunit\" /></ItemGroup></Project>", ct);
            Directory.CreateDirectory(Path.Combine(root, "Demo"));
            await File.WriteAllTextAsync(Path.Combine(root, "Demo", "Demo.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />", ct);
            var evidenceDirectory = Path.Combine(root, ".pipeline-artifacts", "test-evidence");
            Directory.CreateDirectory(evidenceDirectory);
            await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "coverage.cobertura.xml"), evidence, ct);
            await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "workspace"), "/ci/workspace\n", ct);

            // The stand-ins live outside the workspace.
            var fakeDotnet = Path.Combine(tools, "fake-dotnet");
            await WriteScriptAsync(fakeDotnet, """
                #!/bin/sh
                case "$1" in
                  test) : > "$FAKE_TESTS_RAN"; printf 'Test run summary: Passed!\n  total: 2\n' ;;
                  sln) printf 'Project(s)\n----------\nDemo/Demo.csproj\n' ;;
                  msbuild) printf '{"Properties":{"AssemblyName":"Demo"}}\n' ;;
                  tool)
                    while test "$#" -gt 0; do
                      if test "$1" = "--tool-path"; then TOOL_PATH="$2"; fi
                      shift
                    done
                    mkdir -p "$TOOL_PATH"
                    cp "$FAKE_COVERAGE" "$TOOL_PATH/dotnet-coverage"
                    chmod +x "$TOOL_PATH/dotnet-coverage" ;;
                  *) exit 0 ;;
                esac
                """, ct);
            var fakeCoverage = Path.Combine(tools, "fake-dotnet-coverage");
            await WriteScriptAsync(fakeCoverage, """
                #!/bin/sh
                OUT=; LAST=
                case "$1" in
                  collect)
                    while test "$#" -gt 0 && test "$1" != "$DOTNET"; do
                      if test "$1" = "--output"; then OUT="$2"; fi
                      shift
                    done
                    cp "$FAKE_COLLECTED" "$OUT"
                    exec "$@" ;;
                  merge)
                    shift
                    while test "$#" -gt 0; do
                      if test "$1" = "--output"; then OUT="$2"; shift; else LAST="$1"; fi
                      shift
                    done
                    cp "$LAST" "$OUT" ;;
                esac
                """, ct);
            var collectedFile = Path.Combine(tools, "collected.cobertura.xml");
            await File.WriteAllTextAsync(collectedFile, collected, ct);
            var testsRan = Path.Combine(tools, "tests-ran");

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
            startInfo.Environment["FAKE_COVERAGE"] = ToShellPath(fakeCoverage);
            startInfo.Environment["FAKE_COLLECTED"] = ToShellPath(collectedFile);
            startInfo.Environment["FAKE_TESTS_RAN"] = ToShellPath(testsRan);
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            var publishedFile = Path.Combine(root, ".pipeline-quality", "coverage.cobertura.xml");
            return new Run(
                process.ExitCode,
                await standardOutput,
                await standardError,
                File.Exists(publishedFile) ? await File.ReadAllTextAsync(publishedFile, ct) : null,
                File.Exists(testsRan));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }
}
