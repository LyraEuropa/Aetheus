// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// D18-24f: the Linux pipeline of a desktop application (<c>&lt;app&gt;-ci</c>) builds and tests the core from the
/// application's <c>&lt;App&gt;.Linux.slnf</c>, a solution filter that leaves out the projects building on Windows only
/// (the MAUI head and its Windows-only tests). The CI default reads it through <c>APPLICATION_SOLUTION_FILE</c>. The shell
/// is the real one (the template's default run by <c>bash -eu</c> from a file); <c>dotnet</c> and <c>dotnet-coverage</c>
/// are stand-ins that record what they were asked, so what is proved is which solution and which test projects the
/// default selects, not a real compilation (that is the run named in the runbook).
/// </summary>
public sealed class CiSolutionFilterTests
{
    private const string Filter = """
        {
          "solution": {
            "path": "Demo.slnx",
            "projects": [
              "src\\Demo.Core\\Demo.Core.csproj",
              "tests\\Demo.Core.Tests\\Demo.Core.Tests.csproj"
            ]
          }
        }
        """;

    [Fact]
    public async Task ASolutionFilter_BuildsTheFilterAndTestsOnlyTheTestProjectsItNames()
    {
        var run = await RunAsync(new Dictionary<string, string> { ["APPLICATION_SOLUTION_FILE"] = "Demo.Linux.slnf" });

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(run.Calls, call => call.StartsWith("restore Demo.Linux.slnf ", StringComparison.Ordinal));
        Assert.Contains(run.Calls, call => call.StartsWith("build Demo.Linux.slnf ", StringComparison.Ordinal));
        Assert.DoesNotContain(run.Calls, call => call.Contains("Demo.slnx", StringComparison.Ordinal));
        var tested = run.Calls.Where(call => call.StartsWith("test ", StringComparison.Ordinal)).ToList();
        Assert.Single(tested);
        Assert.Contains("tests/Demo.Core.Tests/Demo.Core.Tests.csproj", tested[0], StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, call => call.Contains("Demo.Windows.Tests", StringComparison.Ordinal) && call.StartsWith("test ", StringComparison.Ordinal));
        Assert.Contains("tests/Demo.Core.Tests/Demo.Core.Tests.csproj", run.TestedProjects, StringComparison.Ordinal);
        Assert.DoesNotContain("Windows.Tests", run.TestedProjects, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutASolutionFile_TheDefaultStillFindsTheSolutionOfTheRoot_AndTestsEveryTestProject()
    {
        var run = await RunAsync(new Dictionary<string, string>());

        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains(run.Calls, call => call.StartsWith("build ./Demo.slnx ", StringComparison.Ordinal));
        var tested = run.Calls.Where(call => call.StartsWith("test ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, tested.Count);
        Assert.Contains(tested, call => call.Contains("Demo.Windows.Tests", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Missing.slnf", "names no file of the repository")]
    [InlineData("Demo.csproj", "is no .sln, .slnx or .slnf file")]
    public async Task ASolutionFileThatIsNotOne_FailsAndSaysWhy_NeverFallsBackToAnotherSolution(string file, string reason)
    {
        var run = await RunAsync(new Dictionary<string, string> { ["APPLICATION_SOLUTION_FILE"] = file });

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains(reason, run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain(run.Calls, call => call.StartsWith("build ", StringComparison.Ordinal));
    }

    private sealed record Run(int ExitCode, string Output, string Errors, string[] Calls, string TestedProjects);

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

    private static async Task<Run> RunAsync(IReadOnlyDictionary<string, string> environment)
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-ci.yaml"))!
            .Variables["APPLICATION_CI_COMMANDS"];
        var root = Directory.CreateTempSubdirectory("ci-slnf-").FullName;
        var tools = Directory.CreateTempSubdirectory("ci-slnf-tools-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.slnx"), "<Solution />\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.csproj"), "<Project />\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.Linux.slnf"), Filter, ct);
            await File.WriteAllTextAsync(Path.Combine(root, "global.json"), "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }\n", ct);
            foreach (var (directory, project, text) in new[]
            {
                ("src/Demo.Core", "Demo.Core.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />"),
                ("tests/Demo.Core.Tests", "Demo.Core.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- Microsoft.NET.Test.Sdk xunit --></Project>"),
                ("tests/Demo.Windows.Tests", "Demo.Windows.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- Microsoft.NET.Test.Sdk xunit net11.0-windows10.0.19041.0 --></Project>")
            })
            {
                Directory.CreateDirectory(Path.Combine(root, directory));
                await File.WriteAllTextAsync(Path.Combine(root, directory, project), text, ct);
            }

            var sdk = Directory.CreateDirectory(Path.Combine(tools, "pinned sdk")).FullName;
            await WriteScriptAsync(Path.Combine(sdk, "dotnet"), """
                #!/bin/sh
                echo "$*" >> "$FAKE_LOG"
                case "$1" in
                  test) printf 'Test run summary: Passed!\n  total: 2\n' ;;
                  sln) printf 'Project(s)\n----------\nsrc/Demo.Core/Demo.Core.csproj\ntests/Demo.Core.Tests/Demo.Core.Tests.csproj\ntests/Demo.Windows.Tests/Demo.Windows.Tests.csproj\n' ;;
                  msbuild)
                    case "$*" in
                      *Tests*) printf '{"Properties":{"IsTestProject":"true","AssemblyName":"Tests"}}\n' ;;
                      *) printf '{"Properties":{"AssemblyName":"Demo.Core"}}\n' ;;
                    esac ;;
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
                OUT=
                case "$1" in
                  collect)
                    while test "$#" -gt 0 && test "$1" != "$DOTNET"; do
                      if test "$1" = "--output"; then OUT="$2"; fi
                      shift
                    done
                    printf '<coverage lines-valid="2"><packages /></coverage>' > "$OUT"
                    exec "$@" ;;
                  merge)
                    shift
                    while test "$#" -gt 0; do
                      if test "$1" = "--output"; then OUT="$2"; shift; fi
                      shift
                    done
                    printf '<coverage lines-valid="2"><packages /></coverage>' > "$OUT" ;;
                esac
                """, ct);
            var log = Path.Combine(tools, "calls.log");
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
            startInfo.Environment["DOTNET"] = ToShellPath(Path.Combine(sdk, "dotnet"));
            startInfo.Environment["FAKE_LOG"] = ToShellPath(log);
            startInfo.Environment["FAKE_COVERAGE"] = ToShellPath(Path.Combine(tools, "fake-dotnet-coverage"));
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            var tested = Path.Combine(root, ".pipeline-artifacts", "test-evidence", "tested-projects.txt");
            return new Run(
                process.ExitCode,
                await standardOutput,
                await standardError,
                File.Exists(log) ? await File.ReadAllLinesAsync(log, ct) : [],
                File.Exists(tested) ? await File.ReadAllTextAsync(tested, ct) : string.Empty);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(tools, recursive: true);
        }
    }
}
