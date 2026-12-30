// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// D18-wc18: every CI on the Windows agent (oe-mail-ci 5403, oe-documents-ci 5400, oe-identity-ci 5406, oe-diagnostics-ci
/// 5421) sealed an empty coverage. The agent's service account has its temporary directory under an 8.3 short path
/// (C:\WINDOWS\SERVIC~1\AETHEU~1\AppData\Local\Temp), where the CI default kept the per-project reports, and
/// dotnet-coverage 18.12.0 merge, which reads each input as a file pattern, matches no file through a short-name segment:
/// it writes <c>&lt;packages /&gt;</c> without line totals and succeeds (reproduced with the real tool on LyraEuropa.Mail: 339/342
/// through the long path, an empty report through the short one). The quality then re-measured on Linux, where a
/// Windows-only solution cannot build (oe-diagnostics-quality 5428). The shell is the real one (the template's default
/// run by <c>bash -eu</c> from a file); <c>dotnet</c> and <c>dotnet-coverage</c> are stand-ins: on <c>merge</c> the
/// latter, like the real tool, ignores an input whose Windows long form differs from its own form (cygpath), and writes
/// the empty report when nothing is left. The quality's <c>uname</c> is a shell function standing for the agent's
/// system.
/// </summary>
public sealed class WindowsCiCoverageTests
{
    private const string ReportWithTotals = """
        <?xml version="1.0" encoding="utf-8" standalone="yes"?>
        <coverage line-rate="0.9912280701754386" branch-rate="0.9955555555555555" complexity="239" version="1.9" timestamp="1797553404" lines-covered="339" lines-valid="342" branches-covered="224" branches-valid="225">
          <packages />
        </coverage>
        """;

    /// <summary>What dotnet-coverage 18.12.0 merge wrote when its inputs were named through the short path.</summary>
    private const string EmptyMergedReport = """
        <?xml version="1.0" encoding="utf-8" standalone="yes"?>
        <coverage line-rate="0" branch-rate="0" complexity="0" version="1.9" timestamp="0">
          <packages />
        </coverage>
        """;

    private const string WindowsProject = """
        <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0-windows10.0.19041.0</TargetFramework><UseMaui>true</UseMaui></PropertyGroup></Project>
        """;

    private const string PortableProject = "<Project Sdk=\"Microsoft.NET.Sdk\" />";

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task Ci_UnderAShortNamedTemporaryDirectory_SealsTheMeasuredCoverage()
    {
        var ct = TestContext.Current.CancellationToken;
        var longTemp = Directory.CreateTempSubdirectory("wc18-ServiceProfilesLike-").FullName;
        try
        {
            var shortTemp = await ShortFormAsync(longTemp, ct);
            Assert.True(shortTemp.Contains('~', StringComparison.Ordinal), $"No 8.3 short name for {longTemp} (got {shortTemp}): this volume does not generate them.");

            var run = await RunAsync(Ci, PortableProject, evidence: null, uname: null, mergeEmpty: false, tmpDir: shortTemp);

            Assert.Equal(0, run.ExitCode);
            Assert.Contains("lines-valid=\"342\"", run.Evidence, StringComparison.Ordinal);
            Assert.DoesNotContain("not sealed", run.Errors, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(longTemp, recursive: true);
        }
    }

    [Fact]
    public async Task Ci_NeverSealsAMergedCoverageWithoutLineTotals()
    {
        var run = await RunAsync(Ci, PortableProject, evidence: null, uname: null, mergeEmpty: true, tmpDir: null);

        Assert.Equal(0, run.ExitCode);
        Assert.Null(run.Evidence);
        Assert.Contains("WARNING: the merged coverage has no line totals: it is not sealed, the quality measures it.", run.Errors, StringComparison.Ordinal);
        Assert.True(run.TestsRan);
    }

    [Fact]
    public async Task Quality_OffWindows_FailsForAWindowsSolutionWithoutCiCoverage_AndBuildsNothing()
    {
        var run = await RunAsync(Quality, WindowsProject, evidence: EmptyMergedReport, uname: "Linux", mergeEmpty: false, tmpDir: null);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains("ERROR ./Demo.sln targets Windows (Demo/Demo.csproj ): it builds on a Windows agent only", run.Errors, StringComparison.Ordinal);
        Assert.False(run.Built);
        Assert.False(run.TestsRan);
        Assert.Null(run.Published);
    }

    [Theory]
    [InlineData("MINGW64_NT-10.0-26300", true)]
    [InlineData("Linux", false)]
    public async Task Quality_MeasuresItselfOnWindows_OrForAPortableSolution(string uname, bool windowsSolution)
    {
        var run = await RunAsync(
            Quality, windowsSolution ? WindowsProject : PortableProject, evidence: null, uname: uname, mergeEmpty: false, tmpDir: null);

        Assert.Equal(0, run.ExitCode);
        Assert.DoesNotContain("targets Windows", run.Errors, StringComparison.Ordinal);
        Assert.True(run.Built);
        Assert.True(run.TestsRan);
        Assert.Contains("lines-valid=\"342\"", run.Published, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Quality_OffWindows_ReusesTheCiCoverageOfAWindowsSolution()
    {
        var run = await RunAsync(Quality, WindowsProject, evidence: ReportWithTotals, uname: "Linux", mergeEmpty: false, tmpDir: null);

        Assert.Equal(0, run.ExitCode);
        Assert.False(run.Built);
        Assert.Contains("lines-valid=\"342\"", run.Published, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Ci)]
    [InlineData(Quality)]
    public async Task TheTests_FindThePinnedSdk_FirstOnThePath_AndInDotnetRoot(string variable)
    {
        var run = await RunAsync(variable, PortableProject, evidence: null, uname: "Linux", mergeEmpty: false, tmpDir: null);

        Assert.Equal(0, run.ExitCode);
        Assert.Equal($"{run.Sdk}/dotnet|{run.Sdk}", run.TestHost);
    }

    private const string Ci = "APPLICATION_CI_COMMANDS";
    private const string Quality = "APPLICATION_QUALITY_COMMANDS";

    private sealed record Run(
        int ExitCode, string Output, string Errors, string? Evidence, string? Published, bool Built, bool TestsRan, string? TestHost, string Sdk);

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    private static string Bash() => ExecutableLocator.Require(
        "bash", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\bash.exe" : "/bin/bash");

    private static async Task WriteScriptAsync(string path, string text, CancellationToken ct)
    {
        await File.WriteAllTextAsync(path, text.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    // The Windows 8.3 short form of a directory, in the mixed form (C:/A~1/B~1) the CI's mktemp then works under.
    private static async Task<string> ShortFormAsync(string directory, CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo(Bash())
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("cygpath -m -s \"$1\"");
        startInfo.ArgumentList.Add("short-form");
        startInfo.ArgumentList.Add(directory);
        using var process = Process.Start(startInfo)!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
        return output.Trim();
    }

    private static async Task<Run> RunAsync(
        string variable, string project, string? evidence, string? uname, bool mergeEmpty, string? tmpDir)
    {
        var ct = TestContext.Current.CancellationToken;
        var resource = variable == Ci ? "generic/application-ci.yaml" : "generic/application-quality.yaml";
        var commands = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource(resource))!
            .Variables[variable];
        var root = Directory.CreateTempSubdirectory("windows-ci-coverage-").FullName;
        var tools = Directory.CreateTempSubdirectory("windows-ci-coverage-tools-").FullName;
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
            await File.WriteAllTextAsync(Path.Combine(root, "Demo", "Demo.csproj"), project, ct);
            var evidenceDirectory = Path.Combine(root, ".pipeline-artifacts", "test-evidence");
            if (evidence is not null)
            {
                Directory.CreateDirectory(evidenceDirectory);
                await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "coverage.cobertura.xml"), evidence, ct);
                await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "workspace"), "/ci/workspace\n", ct);
            }

            // The stand-ins live outside the workspace (the CI default archives it).
            // The SDK stand-in is named dotnet in a directory of its own, as a pinned SDK is: a test that starts
            // `dotnet` itself must find it there, first on the PATH, and DOTNET_ROOT must name it (run 5439).
            var sdk = Directory.CreateDirectory(Path.Combine(tools, "pinned sdk")).FullName;
            await WriteScriptAsync(Path.Combine(sdk, "dotnet"), """
                #!/bin/sh
                case "$1" in
                  test) : > "$FAKE_TESTS_RAN"; printf 'Test run summary: Passed!\n  total: 2\n'
                    printf '%s|%s\n' "$(command -v dotnet)" "$DOTNET_ROOT" > "$FAKE_TEST_HOST" ;;
                  build) : > "$FAKE_BUILT" ;;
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
            await WriteScriptAsync(Path.Combine(tools, "fake-dotnet-coverage"), """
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
                      if test "$1" = "--output"; then OUT="$2"; shift
                      elif command -v cygpath >/dev/null 2>&1 && test "$(cygpath -m -l "$1")" != "$(cygpath -m "$1")"; then :
                      else LAST="$1"; fi
                      shift
                    done
                    if test -n "$LAST" && test "$FAKE_MERGE_EMPTY" != true; then cp "$LAST" "$OUT"; else cp "$FAKE_EMPTY" "$OUT"; fi ;;
                esac
                """, ct);
            await File.WriteAllTextAsync(Path.Combine(tools, "collected.cobertura.xml"), ReportWithTotals, ct);
            await File.WriteAllTextAsync(Path.Combine(tools, "empty.cobertura.xml"), EmptyMergedReport, ct);
            var built = Path.Combine(tools, "built");
            var testsRan = Path.Combine(tools, "tests-ran");
            var testHost = Path.Combine(tools, "test-host");
            var commandsFile = Path.Combine(tools, "commands.sh");
            var unameStandIn = uname is null ? string.Empty : "uname() { printf '%s\\n' \"$FAKE_UNAME\"; }\n";
            await File.WriteAllTextAsync(commandsFile, (unameStandIn + commands).ReplaceLineEndings("\n"), new UTF8Encoding(false), ct);

            var startInfo = new ProcessStartInfo(Bash())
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
            startInfo.Environment["DOTNET"] = ToShellPath(Path.Combine(sdk, "dotnet"));
            // The agent's own .NET, which the old defaults left in place for the tests' child processes.
            startInfo.Environment["DOTNET_ROOT"] = OperatingSystem.IsWindows() ? @"C:\agent-own-dotnet" : "/usr/share/agent-own-dotnet";
            startInfo.Environment["FAKE_TEST_HOST"] = ToShellPath(testHost);
            startInfo.Environment["FAKE_COVERAGE"] = ToShellPath(Path.Combine(tools, "fake-dotnet-coverage"));
            startInfo.Environment["FAKE_COLLECTED"] = ToShellPath(Path.Combine(tools, "collected.cobertura.xml"));
            startInfo.Environment["FAKE_EMPTY"] = ToShellPath(Path.Combine(tools, "empty.cobertura.xml"));
            startInfo.Environment["FAKE_MERGE_EMPTY"] = mergeEmpty ? "true" : "false";
            startInfo.Environment["FAKE_BUILT"] = ToShellPath(built);
            startInfo.Environment["FAKE_TESTS_RAN"] = ToShellPath(testsRan);
            startInfo.Environment["FAKE_UNAME"] = uname ?? string.Empty;
            if (tmpDir is not null)
                startInfo.Environment["TMPDIR"] = tmpDir;
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            var evidenceFile = Path.Combine(evidenceDirectory, "coverage.cobertura.xml");
            var publishedFile = Path.Combine(root, ".pipeline-quality", "coverage.cobertura.xml");
            return new Run(
                process.ExitCode,
                await standardOutput,
                await standardError,
                variable == Ci && File.Exists(evidenceFile) ? await File.ReadAllTextAsync(evidenceFile, ct) : null,
                File.Exists(publishedFile) ? await File.ReadAllTextAsync(publishedFile, ct) : null,
                File.Exists(built),
                File.Exists(testsRan),
                File.Exists(testHost) ? (await File.ReadAllTextAsync(testHost, ct)).Trim() : null,
                ToShellPath(sdk));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }
}
