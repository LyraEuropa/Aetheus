// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// R-97, atlas-qa run 4699: V-1 of the disposable stack failed on <c>Bind for 127.0.0.1:24699 failed: port is already
/// allocated</c>. The step that writes the stack environment walked upward from the run's own port (BUILD_RUN_PORT, 20000 +
/// run id % 40000), so lexaidos-qa 4698, preparing at the same time on the same host, took 24698 and 24699 while 4699 took
/// 24699: neither saw the other before a stack was up. A run now owns the class of its id modulo 2000 over 20000-59999, its
/// own port first, and never leaves it. These tests run the template's own step on a real POSIX shell (like
/// <see cref="QaHeldContainerNamesTests"/>), with an <c>ss</c> that lists the listeners given in FAKE_SS_LISTEN: they prove
/// what the step writes, not a real bind. Nothing asserts on the YAML text itself.
/// </summary>
public sealed class QaConcurrentRunPortsTests
{
    private const string Prepare = "Write the disposable stack environment";
    private const string ComposeFile = "docker-compose.yml";

    /// <summary>Two port names, like every stack with a front and a back published on the loopback.</summary>
    private const string Compose = """
        services:
          front:
            image: atlas-front
            ports:
              - "127.0.0.1:${FRONT_PORT:?}:8080"
          back:
            image: atlas-back
            ports:
              - "127.0.0.1:${BACK_PORT:?}:8081"
        """;

    private static readonly PipelineYamlDefinition Template = YamlParsingHelper.Deserializer
        .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!;

    [Fact]
    public async Task TwoRunsWithAdjacentIds_PreparingAtTheSameTime_NeverShareAPort()
    {
        // Neither stack is up yet: the host shows no listener to either run (the race of 4698 and 4699).
        var lexaidos = await PreparedPortsAsync(4698, listening: []);
        var atlas = await PreparedPortsAsync(4699, listening: []);

        Assert.Equal(2, lexaidos.Count);
        Assert.Equal(2, atlas.Count);
        Assert.Empty(lexaidos.Values.Intersect(atlas.Values));
        // Each run starts on its own port, the one BUILD_RUN_PORT gives it.
        Assert.Contains(24698, lexaidos.Values);
        Assert.Contains(24699, atlas.Values);
    }

    [Fact]
    public async Task APortBoundOnTheHost_IsSkipped_WithoutTakingTheNextRunsPort()
    {
        var ports = await PreparedPortsAsync(4698, listening: [24698]);

        Assert.Equal([26698, 28698], ports.Values.Order());
    }

    [Fact]
    public async Task EveryPortOfTheRunBound_FailsTheStep_WithAMessageThatSaysWhy()
    {
        var everyPortOfTheRun = Enumerable.Range(0, 20).Select(slot => 20_000 + (4_698 + slot * 2_000) % 40_000).ToArray();
        using var workspace = await QaWorkspace.WithSealedSourceAsync(Compose);

        var run = await workspace.RunAsync(4698, everyPortOfTheRun);

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(
            "The 20 ports of run 4698 (24698, then every 2000th port of 20000-59999) are all bound on this host or taken by this stack",
            run.Errors,
            StringComparison.Ordinal);
        Assert.False(workspace.Exists(".qa-env"), "The stack environment is not written.");
    }

    private static async Task<Dictionary<string, int>> PreparedPortsAsync(int runId, int[] listening)
    {
        using var workspace = await QaWorkspace.WithSealedSourceAsync(Compose);
        var run = await workspace.RunAsync(runId, listening);
        Assert.True(run.ExitCode == 0, $"Exit code {run.ExitCode}. Errors: {run.Errors}");
        return workspace.Read(".qa-env").Split('\n')
            .Where(line => line.StartsWith("FRONT_PORT=", StringComparison.Ordinal) || line.StartsWith("BACK_PORT=", StringComparison.Ordinal))
            .ToDictionary(
                line => line[..line.IndexOf('=', StringComparison.Ordinal)],
                line => int.Parse(line[(line.IndexOf('=', StringComparison.Ordinal) + 1)..].Trim('\''), System.Globalization.CultureInfo.InvariantCulture),
                StringComparer.Ordinal);
    }

    /// <summary>A scratch workspace: the sealed payload of V, a <c>docker</c> that answers the mail catcher's calls, a
    /// <c>curl</c> that says the catcher is ready, and an <c>ss</c> that lists FAKE_SS_LISTEN as listening on the loopback.</summary>
    private sealed class QaWorkspace : IDisposable
    {
        private const string FakeDocker = """
            #!/bin/sh
            case "$1 $2" in
              "container inspect") echo "Error: No such container: $3" >&2; exit 1 ;;
              "run -d") echo fakecatcherid ;;
              "port "*) echo "127.0.0.1:49153" ;;
            esac
            exit 0
            """;

        private const string FakeSs = """
            #!/bin/sh
            for PORT in ${FAKE_SS_LISTEN:-}; do
              echo "LISTEN 0      4096       127.0.0.1:$PORT      0.0.0.0:*"
            done
            exit 0
            """;

        private QaWorkspace() => Root = Directory.CreateTempSubdirectory("qa-ports-").FullName;

        private string Root { get; }

        private string Bin => Path.Combine(Root, "fakebin");

        public static async Task<QaWorkspace> WithSealedSourceAsync(string compose)
        {
            var workspace = new QaWorkspace();
            Directory.CreateDirectory(workspace.Bin);
            await workspace.WriteExecutableAsync("docker", FakeDocker);
            await workspace.WriteExecutableAsync("ss", FakeSs);
            await workspace.WriteExecutableAsync("curl", "#!/bin/sh\nexit 0\n");
            await workspace.WriteExecutableAsync("sleep", "#!/bin/sh\nexit 0\n");
            await workspace.WriteSealedSourceAsync(".pipeline-artifacts/source.tar.gz", compose);
            workspace.Write(".pipeline-artifacts/source-commit", "0123456789abcdef");
            return workspace;
        }

        public string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative)).ReplaceLineEndings("\n");

        public bool Exists(string relative) => File.Exists(Path.Combine(Root, relative));

        public async Task<(int ExitCode, string Output, string Errors)> RunAsync(int runId, int[] listening)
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
            // The engine replaces its own $(NAME) macros before the shell sees the text: QA_PORT is BUILD_RUN_PORT, the
            // formula of PipelineVariableResolver. The step text goes through a file: a Windows command line cannot carry its
            // quotes and line breaks faithfully.
            var runPort = (20_000 + runId % 40_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var script = YamlParsingHelper.FlattenJobs(Template).SelectMany(stage => stage.Steps).Single(step => step.Name == Prepare).Shell!;
            Write(".step.sh", $"PATH=\"{ToShellPath(Bin)}:$PATH\"; export PATH\n{script.Replace("$(QA_PORT)", runPort, StringComparison.Ordinal)}\n");
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add(".step.sh");
            startInfo.Environment["APPLICATION_QA_MAIL_CATCHER"] = Template.Variables["APPLICATION_QA_MAIL_CATCHER"];
            startInfo.Environment["APPLICATION_QA_MAIL_IMAGE"] = Template.Variables["APPLICATION_QA_MAIL_IMAGE"];
            startInfo.Environment["QA_STACK"] = $"atlas-qa-rollback-{runId}";
            startInfo.Environment["BUILD_BUILDID"] = runId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            startInfo.Environment["COMPOSE_FILE"] = ComposeFile;
            startInfo.Environment["FAKE_SS_LISTEN"] = string.Join(' ', listening);
            startInfo.Environment["WORKSPACE"] = ToShellPath(Root);
            using var process = Process.Start(startInfo)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output, await errors);
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);

        private async Task WriteSealedSourceAsync(string archive, string compose)
        {
            var path = Path.Combine(Root, archive);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var file = File.Create(path);
            await using var gzip = new GZipStream(file, CompressionLevel.Fastest);
            await using var tar = new TarWriter(gzip, leaveOpen: false);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, ComposeFile)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(compose.ReplaceLineEndings("\n") + "\n"))
            };
            await tar.WriteEntryAsync(entry, TestContext.Current.CancellationToken);
        }

        private void Write(string relative, string content)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }

        private async Task WriteExecutableAsync(string name, string content)
        {
            var path = Path.Combine(Bin, name);
            await File.WriteAllTextAsync(path, content.ReplaceLineEndings("\n") + "\n", new UTF8Encoding(false), TestContext.Current.CancellationToken);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        private static string ToShellPath(string path) =>
            OperatingSystem.IsWindows()
                ? "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/')
                : path;
    }
}
