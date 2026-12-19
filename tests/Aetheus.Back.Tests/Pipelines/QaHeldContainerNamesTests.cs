// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// lexaidos-qa run 4287: the Compose file of Lexaidos writes literal container names (<c>container_name: lexaidos-db</c>), its
/// production containers hold those names on the host of the QA agent, so the disposable stack's V-1 could never start
/// ("The container name "/lexaidos-db" is already in use"). The step that prepares the disposable copies (<c>.qa-v</c> and
/// <c>.qa-v1</c>) now renames, in those copies only, a literal name another container already holds to <c>$STACK-name</c>,
/// says so, leaves the names built from variables and the free literal names as written, and refuses a literal name it
/// cannot rewrite safely. These tests run the template's own step on a real POSIX shell (like
/// <see cref="QaMailCatcherAndAccountsTests"/>), with a <c>docker</c> that records its arguments and says which names are
/// held (FAKE_DOCKER_HELD): they prove what the step does, not the real Docker daemon. Nothing asserts on the YAML text itself.
/// </summary>
public sealed class QaHeldContainerNamesTests
{
    private const string Prepare = "Write the disposable stack environment";
    private const string Stack = "lexaidos-qa-rollback-4287";
    private const string ComposeFile = "docker-compose.yml";

    /// <summary>V: held names bare, double-quoted with a comment and single-quoted under a deeper indentation, a free
    /// literal name, and a name built from variables (the rest of the fleet's convention). The line endings are the shell's
    /// (LF) whatever the checkout wrote into this source file (CRLF on Windows with core.autocrlf).</summary>
    private static readonly string VCompose = """
        services:
          db:
            image: postgres:17.12
            container_name: lexaidos-db
          clamav:
            image: clamav/clamav:1.4
            container_name: "lexaidos-clamav"   # the antivirus
          front:
              image: lexaidos-front
              container_name: 'lexaidos-front'
          back:
            image: lexaidos-back
            container_name: lexaidos-back
          worker:
            image: lexaidos-back
            container_name: ${APPNAME:?}-${DEPLOY_ENV:?}-worker
        """.ReplaceLineEndings("\n");

    /// <summary>The retained V-1: a held name shared with V, a held name with a dot, and a free name the dot would match
    /// if it were read as a pattern.</summary>
    private static readonly string V1Compose = """
        services:
          db:
            image: postgres:16.16
            container_name: lexaidos-db
          cache:
            image: redis:7
            container_name: lexaidos.cache
          spare:
            image: redis:7
            container_name: lexaidosXcache
          back:
            image: lexaidos-back
            container_name: lexaidos-back
        """.ReplaceLineEndings("\n");

    private static readonly PipelineYamlDefinition Template = YamlParsingHelper.Deserializer
        .Deserialize<PipelineYamlDefinition>(DeliveryTemplateCatalog.ReadResource("generic/application-qa.yaml"))!;

    private static string StepShell(string name) => YamlParsingHelper.FlattenJobs(Template)
        .SelectMany(stage => stage.Steps).Single(step => step.Name == name).Shell!;

    private static Dictionary<string, string> StepEnvironment(string held) => new(StringComparer.Ordinal)
    {
        ["APPLICATION_QA_MAIL_CATCHER"] = Template.Variables["APPLICATION_QA_MAIL_CATCHER"],
        ["APPLICATION_QA_MAIL_IMAGE"] = Template.Variables["APPLICATION_QA_MAIL_IMAGE"],
        ["QA_STACK"] = Stack,
        ["BUILD_BUILDID"] = "4287",
        ["COMPOSE_FILE"] = ComposeFile,
        ["FAKE_DOCKER_HELD"] = held
    };

    private static void AssertSucceeded((int ExitCode, string Output, string Errors) run) =>
        Assert.True(run.ExitCode == 0, $"Exit code {run.ExitCode}. Errors: {run.Errors}");

    private static string Renamed(string name, string copy) =>
        $">>> The container name {name} of {copy}/{ComposeFile} is held by another container on this host: the disposable stack uses {Stack}-{name}.";

    [Fact]
    public async Task LiteralNamesHeldOnTheHost_AreRenamedInBothCopies_AndEachRenameIsSaid()
    {
        using var workspace = await QaWorkspace.WithSealedSourcesAsync(VCompose, V1Compose);

        var run = await workspace.RunAsync(
            StepShell(Prepare), StepEnvironment("lexaidos-db lexaidos-clamav lexaidos-front lexaidos.cache unrelated"));

        AssertSucceeded(run);
        Assert.Equal(
            VCompose
                .Replace("container_name: lexaidos-db", $"container_name: {Stack}-lexaidos-db", StringComparison.Ordinal)
                .Replace("\"lexaidos-clamav\"", $"\"{Stack}-lexaidos-clamav\"", StringComparison.Ordinal)
                .Replace("'lexaidos-front'", $"'{Stack}-lexaidos-front'", StringComparison.Ordinal) + "\n",
            workspace.Read($".qa-v/{ComposeFile}"));
        Assert.Equal(
            V1Compose
                .Replace("container_name: lexaidos-db", $"container_name: {Stack}-lexaidos-db", StringComparison.Ordinal)
                .Replace("container_name: lexaidos.cache", $"container_name: {Stack}-lexaidos.cache", StringComparison.Ordinal) + "\n",
            workspace.Read($".qa-v1/{ComposeFile}"));
        Assert.Contains(Renamed("lexaidos-db", ".qa-v"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Renamed("lexaidos-clamav", ".qa-v"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Renamed("lexaidos-front", ".qa-v"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Renamed("lexaidos-db", ".qa-v1"), run.Output, StringComparison.Ordinal);
        Assert.Contains(Renamed("lexaidos.cache", ".qa-v1"), run.Output, StringComparison.Ordinal);
        Assert.Equal(5, run.Output.ReplaceLineEndings("\n").Split('\n').Count(line => line.StartsWith(">>> The container name ", StringComparison.Ordinal)));
        // The sealed payloads themselves are never touched: only the throwaway copies are.
        Assert.Equal(VCompose + "\n", await workspace.SealedComposeAsync(".pipeline-artifacts/source.tar.gz"));
        Assert.Equal(V1Compose + "\n", await workspace.SealedComposeAsync(".nminus1/.pipeline-artifacts/source.tar.gz"));
    }

    [Fact]
    public async Task FreeLiteralNames_AndNamesBuiltFromVariables_StayAsWritten()
    {
        using var workspace = await QaWorkspace.WithSealedSourcesAsync(VCompose, V1Compose);

        // The name the worker's variables would build is held too: a name from variables is never looked up nor renamed.
        var run = await workspace.RunAsync(StepShell(Prepare), StepEnvironment("unrelated ${APPNAME:?}-${DEPLOY_ENV:?}-worker"));

        AssertSucceeded(run);
        Assert.Equal(VCompose + "\n", workspace.Read($".qa-v/{ComposeFile}"));
        Assert.Equal(V1Compose + "\n", workspace.Read($".qa-v1/{ComposeFile}"));
        Assert.DoesNotContain(">>> The container name ", run.Output, StringComparison.Ordinal);
        var lookups = workspace.DockerCalls.Where(call => call.StartsWith("container inspect ", StringComparison.Ordinal)).ToList();
        Assert.Contains("container inspect lexaidos-back", lookups);
        Assert.DoesNotContain(lookups, call => call.Contains('$', StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutARetainedV1_OnlyTheCopyOfV_IsPrepared_AndItsHeldNamesAreRenamed()
    {
        using var workspace = await QaWorkspace.WithSealedSourcesAsync(VCompose, v1Compose: null);

        var run = await workspace.RunAsync(StepShell(Prepare), StepEnvironment("lexaidos-db"));

        AssertSucceeded(run);
        Assert.Equal(
            VCompose.Replace("container_name: lexaidos-db", $"container_name: {Stack}-lexaidos-db", StringComparison.Ordinal) + "\n",
            workspace.Read($".qa-v/{ComposeFile}"));
        Assert.Contains(Renamed("lexaidos-db", ".qa-v"), run.Output, StringComparison.Ordinal);
        Assert.False(workspace.Exists($".qa-v1/{ComposeFile}"));
    }

    /// <summary>wordmorrow-qa run 4332: V-1 reads <c>${ENV:?}</c>, V no longer does; V-1 starts from the same .qa-env, so
    /// the name is generated from V-1's Compose file too and receives "qa" (template contract (a)).</summary>
    [Fact]
    public async Task ANameOnlyTheRetainedV1Reads_WithoutDefault_IsWrittenToTheStackEnvironment()
    {
        const string v = """
            services:
              back:
                image: wordmorrow-back
                container_name: wordmorrow-qa-back
            """;
        const string v1 = """
            services:
              back:
                image: wordmorrow-back
                container_name: wordmorrow-${ENV:?}-back
                environment:
                  APP__ENV: ${ENV:?}
            """;
        using var workspace = await QaWorkspace.WithSealedSourcesAsync(v, v1);

        var run = await workspace.RunAsync(StepShell(Prepare), StepEnvironment("unrelated"));

        AssertSucceeded(run);
        Assert.Contains("ENV='qa'", workspace.Read(".qa-env").Split('\n'));
    }

    [Theory]
    [InlineData("container_name: lexaidos db", "lexaidos db")]
    [InlineData("container_name: \"lexaidos|db;rm -rf x\"", "lexaidos|db;rm -rf x")]
    [InlineData("container_name: lexaidos&db", "lexaidos&db")]
    public async Task ALiteralNameTheStepCannotRewriteSafely_FailsTheStep_BeforeAnythingStarts(string line, string name)
    {
        using var workspace = await QaWorkspace.WithSealedSourcesAsync(VCompose, V1Compose.Replace("container_name: lexaidos-back", line, StringComparison.Ordinal));

        var run = await workspace.RunAsync(StepShell(Prepare), StepEnvironment("lexaidos-db"));

        Assert.Equal(1, run.ExitCode);
        Assert.Contains(
            $"The container name '{name}' of .qa-v1/{ComposeFile} holds characters outside [A-Za-z0-9_.-]: the disposable stack cannot be given a name of its own for it.",
            run.Errors,
            StringComparison.Ordinal);
        Assert.DoesNotContain(workspace.DockerCalls, call => call.StartsWith("run ", StringComparison.Ordinal));
        Assert.False(workspace.Exists(".qa-env"), "The stack environment is not written.");
    }

    /// <summary>A scratch workspace: the sealed payloads of V and V-1, a <c>docker</c> that records its arguments, says which
    /// container names are held (FAKE_DOCKER_HELD, separated by spaces) and answers the mail catcher's calls, and a <c>curl</c>
    /// that says the catcher is ready.</summary>
    private sealed class QaWorkspace : IDisposable
    {
        private const string FakeDocker = """
            #!/bin/sh
            printf '%s\n' "$*" >> "$FAKE_DOCKER_LOG"
            case "$1 $2" in
              "compose version") ;;
              "container inspect")
                for HELD in ${FAKE_DOCKER_HELD:-}; do
                  if test "$HELD" = "$3"; then echo '[{"Name": "/'"$3"'"}]'; exit 0; fi
                done
                echo "Error: No such container: $3" >&2; exit 1 ;;
              "run -d") echo fakecatcherid ;;
              "port "*) echo "127.0.0.1:49153" ;;
            esac
            exit 0
            """;

        private QaWorkspace() => Root = Directory.CreateTempSubdirectory("qa-names-").FullName;

        private string Root { get; }

        private string Bin => Path.Combine(Root, "fakebin");

        public IReadOnlyList<string> DockerCalls =>
            File.Exists(Path.Combine(Root, "docker.log"))
                ? [.. File.ReadAllText(Path.Combine(Root, "docker.log")).ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)]
                : [];

        /// <summary>A workspace holding the sealed source of V and, unless <paramref name="v1Compose"/> is null, the retained V-1.</summary>
        public static async Task<QaWorkspace> WithSealedSourcesAsync(string vCompose, string? v1Compose)
        {
            var workspace = new QaWorkspace();
            Directory.CreateDirectory(workspace.Bin);
            await workspace.WriteExecutableAsync("docker", FakeDocker);
            await workspace.WriteExecutableAsync("curl", "#!/bin/sh\nexit 0\n");
            await workspace.WriteExecutableAsync("sleep", "#!/bin/sh\nexit 0\n");
            await workspace.WriteSealedSourceAsync(".pipeline-artifacts/source.tar.gz", vCompose);
            if (v1Compose is not null)
                await workspace.WriteSealedSourceAsync(".nminus1/.pipeline-artifacts/source.tar.gz", v1Compose);
            workspace.Write(".pipeline-artifacts/source-commit", "0123456789abcdef");
            return workspace;
        }

        /// <summary>The Compose file as the sealed payload <paramref name="archive"/> holds it.</summary>
        public async Task<string> SealedComposeAsync(string archive)
        {
            var ct = TestContext.Current.CancellationToken;
            await using var file = File.OpenRead(Path.Combine(Root, archive));
            await using var gzip = new GZipStream(file, CompressionMode.Decompress);
            await using var tar = new TarReader(gzip);
            var entry = (await tar.GetNextEntryAsync(cancellationToken: ct))!;
            using var reader = new StreamReader(entry.DataStream!, Encoding.UTF8);
            return await reader.ReadToEndAsync(ct);
        }

        public string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative)).ReplaceLineEndings("\n");

        public bool Exists(string relative) => File.Exists(Path.Combine(Root, relative));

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
            // The engine replaces its own $(NAME) macros before the shell sees the text: the run's first port. The step text
            // goes through a file: a Windows command line cannot carry its quotes and line breaks faithfully.
            Write(".step.sh", $"PATH=\"{ToShellPath(Bin)}:$PATH\"; export PATH\n{script.Replace("$(QA_PORT)", "23000", StringComparison.Ordinal)}\n");
            startInfo.ArgumentList.Add("-eu");
            startInfo.ArgumentList.Add(".step.sh");
            foreach (var (name, value) in environment)
                startInfo.Environment[name] = value;
            startInfo.Environment["WORKSPACE"] = ToShellPath(Root);
            startInfo.Environment["FAKE_DOCKER_LOG"] = ToShellPath(Path.Combine(Root, "docker.log"));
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
