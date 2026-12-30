// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// A demo repository (a solution, a filter of it, a core project, its tests and Windows-only tests) in which the default
/// commands of application-ci and application-quality run. The shell is the real one (the template's default run by
/// <c>bash -eu</c> from a file); <c>dotnet</c> and <c>dotnet-coverage</c> are stand-ins that record what they were asked.
/// <c>FAKE_UNSTABLE_PROJECT</c> names a test project whose test fails once and passes on its rerun;
/// <c>FAKE_NO_REPORT_PROJECT</c> one whose <c>dotnet-coverage collect</c> writes no report. Each report <c>merge</c> is
/// given is recorded as <c>merge-input &lt;file&gt;</c>.
/// </summary>
internal static class DemoSolutionRun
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

    internal sealed record Run(int ExitCode, string Output, string Errors, string[] Calls, string TestedProjects);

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

    /// <summary>Runs the default commands of <paramref name="template"/> (ci or quality) in the demo repository, whose project
    /// files can be replaced, and whose commands <paramref name="rewrite"/> can change before they run.</summary>
    internal static async Task<Run> RunAsync(
        string template, IReadOnlyDictionary<string, string> environment,
        string? core = null, string? coreTests = null, string? windowsTests = null, Func<string, string>? rewrite = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource($"generic/application-{template}.yaml"))!
            .Variables[$"APPLICATION_{template.ToUpperInvariant()}_COMMANDS"];
        if (rewrite is not null) commands = rewrite(commands);
        var root = Directory.CreateTempSubdirectory("demo-solution-").FullName;
        var tools = Directory.CreateTempSubdirectory("demo-solution-tools-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.slnx"), "<Solution />\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.csproj"), "<Project />\n", ct);
            await File.WriteAllTextAsync(Path.Combine(root, "Demo.Linux.slnf"), Filter, ct);
            await File.WriteAllTextAsync(Path.Combine(root, "global.json"), "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }\n", ct);
            foreach (var (directory, project, text) in new[]
            {
                ("src/Demo.Core", "Demo.Core.csproj", core ?? "<Project Sdk=\"Microsoft.NET.Sdk\" />"),
                ("tests/Demo.Core.Tests", "Demo.Core.Tests.csproj", coreTests ?? "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /><PackageReference Include=\"xunit\" /></ItemGroup></Project>"),
                ("tests/Demo.Windows.Tests", "Demo.Windows.Tests.csproj", windowsTests ?? "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0-windows10.0.19041.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /><PackageReference Include=\"xunit\" /></ItemGroup></Project>")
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
                  test)
                    if test -n "${FAKE_UNSTABLE_PROJECT:-}"; then
                      case "$*" in
                        *--results-directory*)
                          while test "$1" != "--results-directory"; do shift; done
                          printf '<UnitTestResult testName="Demo.Tests.Unstable" outcome="Passed" />\n' > "$2/rerun.trx"
                          exit 0 ;;
                        *"$FAKE_UNSTABLE_PROJECT"*)
                          printf 'failed Demo.Tests.Unstable (1ms)\n  boom\nTest run summary: Failed!\n'
                          exit 2 ;;
                      esac
                    fi
                    printf 'Test run summary: Passed!\n  total: 2\n' ;;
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
                    ASKED="$*"
                    while test "$#" -gt 0 && test "$1" != "$DOTNET"; do
                      if test "$1" = "--output"; then OUT="$2"; fi
                      shift
                    done
                    if test -z "${FAKE_NO_REPORT_PROJECT:-}" || ! printf '%s' "$ASKED" | grep -qF "$FAKE_NO_REPORT_PROJECT"; then
                      printf '<coverage lines-valid="2"><packages /></coverage>' > "$OUT"
                    fi
                    exec "$@" ;;
                  merge)
                    shift
                    while test "$#" -gt 0; do
                      case "$1" in
                        --output) OUT="$2"; shift ;;
                        --output-format) shift ;;
                        --*) ;;
                        *) echo "merge-input $(basename "$1")" >> "$FAKE_LOG" ;;
                      esac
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
