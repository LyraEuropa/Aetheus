// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// lexaidos-qa run 4026: <c>docker compose up --wait</c> of V timed out on a back that crashed on start, the step failed and
/// left the stack running, and its teardown waited 41 minutes in the queue of the single agent while the back restarted in a
/// loop (and disturbed the host network of aetheus-demo run 4036). Every QA step that brings the stack up now stops its
/// containers when that fails, after its diagnostics, and still fails with its own message. These tests run the template's
/// own steps on a real POSIX shell (like <see cref="QaMailCatcherAndAccountsTests"/>), with a <c>docker</c> that records its
/// arguments and refuses <c>compose up</c>: they prove what the steps do, not the real Docker daemon. Nothing asserts on the
/// YAML text itself.
/// </summary>
public sealed class QaFailedStartStopsTheStackTests
{
    private const string Stack = "atlas-qa-rollback-42";
    private const string ComposeFile = "docker-compose.yml";

    private static readonly PipelineYamlDefinition Template = YamlParsingHelper.Deserializer
        .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!;

    public static TheoryData<string, string, string> StepsThatBringTheStackUp => new()
    {
        { "Deploy V-1 baseline or attest first-release bootstrap", ".qa-v1", "V-1 did not start in the disposable stack." },
        { "Deploy V on the baseline database", ".qa-v", "V did not start in the disposable stack." },
        { "Roll back to V-1 or attest bootstrap", ".qa-v1", "V-1 does not start on the database of V: rolling back would fail." }
    };

    [Theory]
    [MemberData(nameof(StepsThatBringTheStackUp))]
    public async Task AStackThatDoesNotStart_IsStoppedAfterItsDiagnostics_AndTheStepFailsWithItsMessage(
        string step, string sourceDirectory, string message)
    {
        using var workspace = QaWorkspace.Create(sourceDirectory);

        var run = await workspace.RunAsync(StepShell(step), StepEnvironment());

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(message, LastLine(run.Errors));
        var calls = workspace.DockerCalls;
        var compose = $"compose -p {Stack} --env-file ../.qa-env -f {ComposeFile}";
        var logs = calls.ToList().FindIndex(call => call.StartsWith($"{compose} logs ", StringComparison.Ordinal));
        var stop = calls.ToList().FindIndex(call => call == $"{compose} stop --timeout 10");
        Assert.True(logs >= 0, "The logs of the stack are printed. Calls: " + string.Join(" | ", calls));
        Assert.True(stop > logs, "The stack is stopped after its logs. Calls: " + string.Join(" | ", calls));
        // Stopped, not removed: the containers and volumes stay for the teardown.
        Assert.DoesNotContain(calls, call => call.Contains(" down", StringComparison.Ordinal) || call.StartsWith("rm ", StringComparison.Ordinal));
        Assert.Contains("ProductionConfigGuard", run.Errors, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(StepsThatBringTheStackUp))]
    public async Task AStopThatFails_SaysSo_AndTheStepStillFailsWithItsOwnMessage(string step, string sourceDirectory, string message)
    {
        using var workspace = QaWorkspace.Create(sourceDirectory);
        var environment = StepEnvironment();
        environment["FAKE_COMPOSE_STOP_ERR"] = "Cannot connect to the Docker daemon";

        var run = await workspace.RunAsync(StepShell(step), environment);

        Assert.Equal(1, run.ExitCode);
        Assert.Equal(message, LastLine(run.Errors));
        Assert.Contains("Cannot connect to the Docker daemon", run.Errors, StringComparison.Ordinal);
        Assert.Contains(
            $"ERROR docker compose stop of {Stack} failed (its error is above): its containers may restart until the teardown.",
            run.Errors,
            StringComparison.Ordinal);
    }

    private static string StepShell(string name) => YamlParsingHelper.FlattenJobs(Template)
        .SelectMany(stage => stage.Steps).Single(step => step.Name == name).Shell!;

    private static Dictionary<string, string> StepEnvironment() => new(StringComparer.Ordinal)
    {
        ["APPLICATION_QA_ENV_ISOLATION"] = Template.Variables["APPLICATION_QA_ENV_ISOLATION"],
        ["APPLICATION_QA_MAIL_CATCHER"] = Template.Variables["APPLICATION_QA_MAIL_CATCHER"],
        ["APPLICATION_QA_V1_IMAGES"] = Template.Variables["APPLICATION_QA_V1_IMAGES"],
        ["APPLICATION_QA_V1_SDK"] = Template.Variables["APPLICATION_QA_V1_SDK"],
        ["APPLICATION_QA_BUILDX_SETUP"] = Template.Variables["APPLICATION_QA_BUILDX_SETUP"],
        ["QA_STACK"] = Stack,
        ["QA_MODE"] = "NMinusOne",
        ["COMPOSE_FILE"] = ComposeFile
    };

    private static string LastLine(string text) =>
        text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1];

    /// <summary>A scratch workspace: the unpacked source the step brings up, its environment file, and a <c>docker</c> that
    /// records its arguments, refuses <c>compose up</c> like a service that crashes on start, and fails <c>compose stop</c>
    /// when FAKE_COMPOSE_STOP_ERR is set.</summary>
    private sealed class QaWorkspace : IDisposable
    {
        private const string FakeDocker = """
            #!/bin/sh
            printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
            case "$1" in
              compose)
                case " $* " in
                  *" up "*) echo "dependency failed to start: container $QA_STACK-back-1 is unhealthy" >&2; exit 1 ;;
                  *" ps -a "*) echo "$QA_STACK-back-1  Restarting (139) 2 seconds ago" ;;
                  *" logs "*) echo "back-1  | ProductionConfigGuard refused the configuration" ;;
                  *" stop "*) if test -n "${FAKE_COMPOSE_STOP_ERR:-}"; then echo "$FAKE_COMPOSE_STOP_ERR" >&2; exit 1; fi ;;
                esac ;;
              network) if test "$2" = ls; then echo net1; fi ;;
            esac
            exit 0
            """;

        private QaWorkspace() => Root = Directory.CreateTempSubdirectory("qa-stop-").FullName;

        private string Root { get; }

        private string Bin => Path.Combine(Root, "fakebin");

        public IReadOnlyList<string> DockerCalls =>
            File.Exists(Path.Combine(Root, "docker.log"))
                ? [.. File.ReadAllText(Path.Combine(Root, "docker.log")).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)]
                : [];

        public static QaWorkspace Create(string sourceDirectory)
        {
            var workspace = new QaWorkspace();
            workspace.Write(Path.Combine(sourceDirectory, ComposeFile), "services: {}\n");
            workspace.Write(".qa-env", "ENV='qa'\n");
            workspace.Write(Path.Combine("fakebin", "docker"), FakeDocker);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(Path.Combine(workspace.Bin, "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return workspace;
        }

        public async Task<(int ExitCode, string Output, string Errors)> RunAsync(string script, Dictionary<string, string> environment)
        {
            var ct = TestContext.Current.CancellationToken;
            var shell = ExecutableLocator.Require("sh", OperatingSystem.IsWindows() ? @"C:\Program Files\Git\bin\sh.exe" : "/bin/sh");
            var startInfo = new ProcessStartInfo(shell)
            {
                WorkingDirectory = Root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            // The step text goes through a file: a Windows command line cannot carry its quotes and line breaks faithfully.
            Write(".step.sh", $"PATH=\"{ToShellPath(Bin)}:$PATH\"; export PATH\n{script}\n");
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add(".step.sh");
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            startInfo.Environment["FAKE_DOCKER_LOG"] = ToShellPath(Path.Combine(Root, "docker.log"));
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output, await errors);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }

        private static string ToShellPath(string path) =>
            OperatingSystem.IsWindows()
                ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
                : path;
    }
}
