// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-72: a failed test must be readable where the user looks. The generic QA default runs the
/// project's tests; the runner prints each failure where it happens, far above its summary, and the run page's
/// failed-step card shows only the lines marked as errors (the exit code, here). The default therefore repeats
/// the failed tests, name and message, at the end of the step, each line marked ERROR. The shell is the real
/// one (the template's own default text run by <c>sh -eu -c</c>, as the QA step runs it); only <c>dotnet</c> is a
/// stand-in that prints what a real runner printed (output captured from <c>dotnet test</c> 10.0.403 on
/// xunit.v3 with Microsoft.Testing.Platform, and on xunit 2.9 with VSTest), so these tests prove the recap on the
/// real shell path, not the runner's own output format on another SDK.
/// </summary>
public sealed class QaDefaultFailedTestRecapTests
{
    internal const string MtpFailure = """
        Running tests from /src/bin/Release/net10.0/Mini.Tests.dll (net10.0|x64)
        failed MiniTests.ThisOneFails_WithAName (119ms)
          from /src/bin/Release/net10.0/Mini.Tests.dll (net10.0|x64)
          Assert.Equal() Failure: Strings differ
                     ↓ (pos 0)
          Expected: "expected"
          Actual:   "actual"
                     ↑ (pos 0)
            at MiniTests.ThisOneFails_WithAName() in /src/T.cs:6
            at System.Reflection.MethodBaseInvoker.InterpretedInvoke_Method(Object obj, IntPtr* args)
        /src/bin/Release/net10.0/Mini.Tests.dll (net10.0|x64) failed with 1 error(s) (820ms)
        Exit code: 2
          Error output: ApiBaseUrl 'ftp://api.showcase.example/' is not an absolute http(s) address: the preferences stay in this browser.

        Test run summary: Failed!
          total: 2
          failed: 1
          succeeded: 1
          skipped: 0
          duration: 1s 644ms
        Test run completed with non-success exit code: 2 (see: https://aka.ms/testingplatform/exitcodes)
        """;

    internal const string VsTestFailure = """
        Test run for /src/bin/Release/net10.0/MiniVs.Tests.dll (.NETCoreApp,Version=v10.0)
        A total of 1 test files matched the specified pattern.
        [xUnit.net 00:00:00.45]     MiniTests.ThisOneFails_WithAName [FAIL]
          Failed MiniTests.ThisOneFails_WithAName [100 ms]
          Error Message:
           Assert.Equal() Failure: Strings differ
                   ↓ (pos 0)
        Expected: "expected"
        Actual:   "actual"
                   ↑ (pos 0)
          Stack Trace:
             at MiniTests.ThisOneFails_WithAName() in /src/T.cs:line 6
           at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)

        Failed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2, Duration: 122 ms - MiniVs.Tests.dll (net10.0)
        """;

    /// <summary>N9 (Wordmorrow QA run 4019): a VSTest run whose output holds an EF Core logger block, indented six spaces,
    /// whose line starts with "Failed", beside two real failures, one of them a theory with arguments and a sub-millisecond
    /// duration.</summary>
    internal const string VsTestFailureBesideEfCoreLog = """
        Test run for /src/bin/Release/net10.0/MiniVs.Tests.dll (.NETCoreApp,Version=v10.0)
        A total of 1 test files matched the specified pattern.
        fail: Microsoft.EntityFrameworkCore.Database.Command[20102]
              Failed executing DbCommand (38ms) [Parameters=[@p0='?' (DbType = Int32)], CommandType='Text', CommandTimeout='30']
              SELECT 1
        [xUnit.net 00:00:00.45]     MiniTests.ThisOneFails_WithAName [FAIL]
          Failed MiniTests.ThisOneFails_WithAName [100 ms]
          Error Message:
           boom
          Stack Trace:
             at MiniTests.ThisOneFails_WithAName() in /src/T.cs:line 6
          Failed MiniTests.Theory_Fails(x: 1, y: "a b") [< 1 ms]
          Error Message:
           theory boom
          Stack Trace:
             at MiniTests.Theory_Fails(Int32 x, String y) in /src/T.cs:line 12

        Failed!  - Failed:     2, Passed:     1, Skipped:     0, Total:     3, Duration: 122 ms - MiniVs.Tests.dll (net10.0)
        """;

    /// <summary>The recap of <see cref="VsTestFailureBesideEfCoreLog"/>: the two tests, never the EF Core log line.</summary>
    internal static readonly string[] VsTestFailureBesideEfCoreLogRecap =
    [
        "ERROR The tests that failed (repeated from the run above):",
        "ERROR   Failed MiniTests.ThisOneFails_WithAName [100 ms]",
        "ERROR   Error Message:",
        "ERROR    boom",
        "ERROR   Failed MiniTests.Theory_Fails(x: 1, y: \"a b\") [< 1 ms]",
        "ERROR   Error Message:",
        "ERROR    theory boom"
    ];

    /// <summary>The rerun announcement of <paramref name="output"/>: the names the default extracted from the failed run.</summary>
    internal static string[] RerunNames(string output)
    {
        const string marker = "failed test(s) once: ";
        var line = Assert.Single(output.ReplaceLineEndings("\n").Split('\n'), l => l.Contains(marker, StringComparison.Ordinal));
        return [.. line[(line.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)];
    }

    internal const string MtpGlobalJson = """{ "test": { "runner": "Microsoft.Testing.Platform" } }""";
    internal const string NoRunnerGlobalJson = """{ "sdk": { "version": "10.0.100" } }""";

    [Fact]
    public async Task FailedMtpTest_IsRepeatedAtTheEnd_WithItsNameAndMessage_AndTheQaGoesOn()
    {
        var run = await RunQaDefaultAsync(MtpGlobalJson, "Microsoft.NET.Test.Sdk xunit.v3", MtpFailure, exitCode: 2);

        AssertGoesOnGradedF(run);
        // The live log still holds the runner's own output, unchanged.
        Assert.Contains("failed MiniTests.ThisOneFails_WithAName (119ms)", run.Output, StringComparison.Ordinal);
        Assert.Contains("Test run summary: Failed!", run.Output, StringComparison.Ordinal);
        var recap = ErrorLines(run.Errors).Where(line => !line.Contains("graded F", StringComparison.Ordinal));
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
            recap);
    }

    [Fact]
    public async Task FailedVsTestTest_IsRepeatedAtTheEnd_WithItsNameAndMessage()
    {
        var run = await RunQaDefaultAsync(NoRunnerGlobalJson, "Microsoft.NET.Test.Sdk xunit", VsTestFailure, exitCode: 1);

        AssertGoesOnGradedF(run);
        var recap = ErrorLines(run.Errors);
        Assert.Contains("ERROR   Failed MiniTests.ThisOneFails_WithAName [100 ms]", recap);
        Assert.Contains("ERROR    Assert.Equal() Failure: Strings differ", recap);
        Assert.Contains("ERROR Expected: \"expected\"", recap);
        Assert.Contains("ERROR Actual:   \"actual\"", recap);
        Assert.DoesNotContain(recap, line => line.Contains("at MiniTests", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EfCoreFailedLogLine_IsNoFailedTest_AndTheRealVsTestFailuresAreRepeatedAndRerunByName()
    {
        var run = await RunQaDefaultAsync(NoRunnerGlobalJson, "Microsoft.NET.Test.Sdk xunit", VsTestFailureBesideEfCoreLog, exitCode: 1);

        AssertGoesOnGradedF(run);
        Assert.Equal(
            VsTestFailureBesideEfCoreLogRecap,
            ErrorLines(run.Errors).Where(line => !line.Contains("graded F", StringComparison.Ordinal)));
        Assert.DoesNotContain("not rerun", run.Errors, StringComparison.Ordinal);
        Assert.Equal(["MiniTests.Theory_Fails", "MiniTests.ThisOneFails_WithAName"], RerunNames(run.Output));
        Assert.Contains("rerunning its 2 failed test(s) once:", run.Output, StringComparison.Ordinal);
    }

    /// <summary>PIPE-28: a crashed session is no test result: the QA still fails with the runner's code.</summary>
    [Fact]
    public async Task PIPE28_AnAbortedSession_StillFailsTheQa()
    {
        var run = await RunQaDefaultAsync(MtpGlobalJson, "Microsoft.NET.Test.Sdk xunit.v3", MtpFailure, exitCode: 7);

        Assert.Equal(7, run.ExitCode);
        Assert.DoesNotContain("QA_CURRENT_INTEGRATION_GATE_STATUS", run.Output, StringComparison.Ordinal);
    }

    /// <summary>PIPE-28: VSTest gives 1 to failed tests and to nothing else: a killed process that had printed one is no result.</summary>
    [Fact]
    public async Task PIPE28_AVsTestCodeOtherThanOne_StillFailsTheQa()
    {
        var run = await RunQaDefaultAsync(NoRunnerGlobalJson, "Microsoft.NET.Test.Sdk xunit", VsTestFailure, exitCode: 137);

        Assert.Equal(137, run.ExitCode);
        Assert.DoesNotContain("QA_CURRENT_INTEGRATION_GATE_STATUS", run.Output, StringComparison.Ordinal);
    }

    /// <summary>PIPE-28: tests the CI saw fail on this very source are not run again, and are never called passed.</summary>
    [Fact]
    public async Task PIPE28_TestsTheCiSawFail_AreCarriedOver_NeverCalledPassed()
    {
        var run = await RunQaDefaultAsync(
            MtpGlobalJson, "Microsoft.NET.Test.Sdk xunit.v3", "the tests must not run", exitCode: 0, ciFailedTests: "A.B.Fails\n");

        AssertGoesOnGradedF(run);
        Assert.Contains("ERROR   A.B.Fails", run.Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("the tests must not run", run.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("passed", run.Output, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertGoesOnGradedF((int ExitCode, string Output, string Errors) run)
    {
        Assert.True(run.ExitCode == 0, run.Errors);
        Assert.Contains("##aetheus[setvariable name=QA_CURRENT_INTEGRATION_GATE_STATUS]1", run.Output, StringComparison.Ordinal);
        Assert.Contains("graded F", run.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PassingRun_RepeatsNothing_AndSucceeds()
    {
        var run = await RunQaDefaultAsync(
            MtpGlobalJson, "Microsoft.NET.Test.Sdk xunit.v3", "Test run summary: Passed!\n  total: 2\n", exitCode: 0);

        Assert.Equal(0, run.ExitCode);
        Assert.Contains("Test run summary: Passed!", run.Output, StringComparison.Ordinal);
        Assert.Empty(ErrorLines(run.Errors));
    }

    [Fact]
    public async Task MoreThanTwentyFailures_AreCappedWithTheirCount()
    {
        var output = new StringBuilder();
        for (var index = 1; index <= 22; index++)
            output.Append($"failed Suite.Test{index} (1ms)\n  from x.dll (net10.0|x64)\n  boom {index}\n    at Suite.Test{index}()\n");
        output.Append("Test run summary: Failed!\n");

        var run = await RunQaDefaultAsync(MtpGlobalJson, "Microsoft.NET.Test.Sdk xunit.v3", output.ToString(), exitCode: 2);

        var recap = ErrorLines(run.Errors);
        Assert.Contains("ERROR failed Suite.Test20 (1ms)", recap);
        Assert.DoesNotContain("ERROR failed Suite.Test21 (1ms)", recap);
        Assert.Contains("ERROR 2 more failed test(s) are not repeated here: see the run above.", recap);
    }

    private static string[] ErrorLines(string errors) =>
        [.. errors.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith("ERROR ", StringComparison.Ordinal))];

    private static string QaDefaultCommands() =>
        YamlParsingHelper.Deserializer
            .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!
            .Variables["APPLICATION_QA_COMMANDS"];

    private static string ToShellPath(string path) =>
        OperatingSystem.IsWindows()
            ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
            : path;

    /// <summary>Runs the QA default in a workspace holding a sealed source of one test project, with a
    /// <c>dotnet</c> whose <c>test</c> prints <paramref name="testOutput"/> and exits with
    /// <paramref name="exitCode"/> (restore and build succeed). The project is <paramref name="testProject"/>: its whole XML,
    /// or the packages it references, separated by spaces.</summary>
    internal static async Task<(int ExitCode, string Output, string Errors)> RunQaDefaultAsync(
        string globalJson, string testProject, string testOutput, int exitCode, string? ciFailedTests = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("qa-recap-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".pipeline-artifacts"));
            await WriteSourceArchiveAsync(Path.Combine(root, ".pipeline-artifacts", "source.tar.gz"), globalJson, ProjectXml(testProject), ct);

            if (ciFailedTests is not null)
            {
                var evidence = Directory.CreateDirectory(Path.Combine(root, ".pipeline-artifacts", "test-evidence")).FullName;
                await File.WriteAllTextAsync(Path.Combine(evidence, "failed-tests.txt"), ciFailedTests, ct);
            }

            var fakeDotnet = Path.Combine(root, "fake-dotnet");
            await File.WriteAllTextAsync(
                fakeDotnet,
                "#!/bin/sh\ncase \"$1\" in\n  test) cat \"$FAKE_TEST_OUTPUT\"; exit \"$FAKE_TEST_EXIT\" ;;\n  *) exit 0 ;;\nesac\n",
                ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(fakeDotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var outputFile = Path.Combine(root, "fake-test-output.txt");
            await File.WriteAllTextAsync(outputFile, testOutput.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), ct);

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
            // The QA step's own line: sh -eu -c "$APPLICATION_QA_COMMANDS". The commands come from a file: quoted for Windows
            // on the command line of a process, their \" would not reach the shell as they are written.
            await File.WriteAllTextAsync(Path.Combine(root, "commands.sh"), QaDefaultCommands(), new UTF8Encoding(false), ct);
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("exec bash -eu -c \"$(cat commands.sh)\"");
            startInfo.Environment["DOTNET"] = ToShellPath(fakeDotnet);
            startInfo.Environment["FAKE_TEST_OUTPUT"] = ToShellPath(outputFile);
            startInfo.Environment["FAKE_TEST_EXIT"] = exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var process = Process.Start(startInfo)!;
            var standardOutput = process.StandardOutput.ReadToEndAsync(ct);
            var standardError = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await standardOutput, await standardError);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string ProjectXml(string testProject) => testProject.StartsWith('<')
        ? testProject
        : $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{string.Concat(testProject.Split(' ').Select(package => $"<PackageReference Include=\"{package}\" />"))}</ItemGroup></Project>";

    private static async Task WriteSourceArchiveAsync(
        string path, string globalJson, string projectXml, CancellationToken ct)
    {
        await using var file = File.Create(path);
        await using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        await using var tar = new TarWriter(gzip, leaveOpen: false);
        foreach (var (name, content) in new[]
                 {
                     ("Demo.sln", "Microsoft Visual Studio Solution File\n"),
                     ("global.json", globalJson),
                     ("Demo.Tests/Demo.Tests.csproj", projectXml)
                 })
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content))
            };
            await tar.WriteEntryAsync(entry, ct);
        }
    }
}
