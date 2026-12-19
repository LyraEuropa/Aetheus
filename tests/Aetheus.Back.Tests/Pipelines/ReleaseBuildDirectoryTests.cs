// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Text;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Services;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// Recette R-7: the default Docker Compose deployments (<c>application-release-fast</c> and the production core
/// <c>application-deploy-prod-core</c>) build every release in a new, empty directory, so nothing a previous release left
/// can reach the build, while what must outlive a release stays outside it. These tests run the shell each template ships,
/// with a real <c>sh</c> and a recording stand-in for <c>docker</c>, and observe the file system and the calls. What they do
/// not prove is a Docker Compose start on a server (the stand-in answers every call): that is the real run of a deployment.
/// </summary>
public sealed class ReleaseBuildDirectoryTests : IDisposable
{
    private const string Fast = "fast";
    private const string Core = "core";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "release-build-" + Guid.NewGuid().ToString("N"));
    private readonly string _workspace;
    private readonly string _binaries;
    private readonly string _deployDirectory;
    private int _releaseNumber;

    public ReleaseBuildDirectoryTests()
    {
        _workspace = Path.Combine(_root, "workspace");
        _binaries = Path.Combine(_root, "bin");
        _deployDirectory = Path.Combine(_root, "deploy");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_binaries);
        var root = _root.Replace('\\', '/');
        // Records every call with the directory it runs in and the release it is given (APP_VERSION); `config` prints, for
        // each relative path listed in <root>/binds, the absolute bind mount Docker Compose would resolve inside the
        // directory it runs in; `up` fails while <root>/fail-up exists, and once when <root>/fail-up-once exists; `build` prints
        // <root>/fail-build and fails while that file exists. O-41: a build (`build`, or `up --build`) run in the directory
        // written in <root>/unbuildable fails on a NuGet advisory, as a sealed source that no longer restores; a build that
        // succeeds moves every image name listed in <root>/build-names onto a new image (sha256:new), as Compose does;
        // `config` starts with <root>/services. The image store is <root>/images, one file per name holding its id
        // (`tag`, `image inspect`, `image rm`, `image ls --filter reference=<prefix>*`); `ps -a -q` lists the first field of
        // each line of <root>/containers (id|service|oneoff|image id|image name), `inspect` prints the other fields.
        var fakeDocker = Path.Combine(_binaries, "docker");
        File.WriteAllText(fakeDocker, $$"""
            #!/bin/sh
            printf 'cwd=%s args=%s version=%s\n' "$PWD" "$*" "${APP_VERSION:-}" >> "{{root}}/docker-calls"
            images="{{root}}/images"
            ref_file() { printf '%s/%s' "$images" "$(printf '%s' "$1" | tr '/:' '+=')"; }
            for last; do :; done
            case "$1" in
              ps) if [ -f "{{root}}/containers" ]; then cut -d'|' -f1 "{{root}}/containers"; fi; exit 0 ;;
              inspect) if [ -f "{{root}}/containers" ]; then grep "^$last|" "{{root}}/containers" | cut -d'|' -f2-; fi; exit 0 ;;
              tag)
                mkdir -p "$images"
                if [ -f "$(ref_file "$2")" ]; then id="$(cat "$(ref_file "$2")")"; else id="$2"; fi
                printf '%s' "$id" > "$(ref_file "$3")"
                exit 0 ;;
              image)
                case "$2" in
                  inspect) [ -f "$(ref_file "$last")" ] || exit 1; cat "$(ref_file "$last")"; echo; exit 0 ;;
                  rm) [ -f "$(ref_file "$last")" ] || exit 1; rm -f "$(ref_file "$last")"; exit 0 ;;
                  ls)
                    prefix=""
                    for arg; do case "$arg" in reference=*) prefix="${arg#reference=}"; prefix="${prefix%\*}" ;; esac; done
                    if [ -d "$images" ]; then
                      for file in "$images"/*; do
                        [ -f "$file" ] || continue
                        ref="$(basename "$file" | tr '+=' '/:')"
                        case "$ref" in "$prefix"*) echo "$ref" ;; esac
                      done
                    fi
                    exit 0 ;;
                esac ;;
            esac
            case " $* " in
              *" build "*|*" --build "*)
                if [ -f "{{root}}/unbuildable" ] && [ "$PWD" = "$(cat "{{root}}/unbuildable")" ]; then
                  echo "#12 4.2 /src/Api/Api.csproj : error NU1903: Warning As Error: Package 'Zz.Package' 1.0.0 has a known high severity vulnerability" >&2
                  exit 1
                fi ;;
            esac
            case " $* " in
              *" config "*)
                if [ -f "{{root}}/services" ]; then cat "{{root}}/services"; fi
                if [ -f "{{root}}/binds" ]; then
                  while IFS= read -r relative; do
                    printf '    - type: bind\n      source: %s/%s\n      target: /x\n' "$PWD" "$relative"
                  done < "{{root}}/binds"
                fi
                printf '    - type: volume\n      source: named-volume\n      target: /y\n'
                ;;
              *" build "*)
                if [ -f "{{root}}/fail-build" ]; then cat "{{root}}/fail-build" >&2; exit 1; fi
                if [ -f "{{root}}/build-names" ]; then
                  mkdir -p "$images"
                  while IFS= read -r name; do printf 'sha256:new' > "$(ref_file "$name")"; done < "{{root}}/build-names"
                fi
                ;;
              *" up "*)
                if [ -f "{{root}}/fail-up" ]; then exit 1; fi
                if [ -f "{{root}}/fail-up-once" ]; then
                  rm -f "{{root}}/fail-up-once"
                  if [ -f "{{root}}/on-failed-up" ]; then sh "{{root}}/on-failed-up"; fi
                  exit 1
                fi
                ;;
            esac
            exit 0
            """.Replace("\r\n", "\n"), new UTF8Encoding(false));
        // A file written on Linux is not executable: `command -v docker` then skips the stand-in and finds the host's real docker.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fakeDocker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose()
    {
        TestDirectories.Delete(_root);
    }

    private static string CommandsOf(string template) => template == Fast
        ? YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(
            DeliveryTemplateCatalog.ReadResource("generic/application-release-fast.yaml"))!.Variables["APPLICATION_RELEASE_FAST_COMMANDS"]
        : YamlParsingHelper.Deserializer.Deserialize<PipelineYamlDefinition>(
            DeliveryTemplateCatalog.ReadResource("generic/application-deploy-prod-core-v1.yaml"))!.Variables["APPLICATION_DEPLOY_PROD_COMMANDS"];

    private static string PosixShell()
    {
        foreach (var candidate in new[] { "/bin/sh", "/usr/bin/sh", @"C:\Program Files\Git\usr\bin\sh.exe", @"C:\Program Files\Git\bin\sh.exe" })
            if (File.Exists(candidate)) return candidate;
        throw new InvalidOperationException("No POSIX sh was found: the shell the template ships cannot be run.");
    }

    private static (int ExitCode, string Output) Run(
        string fileName, IEnumerable<string> arguments, string workingDirectory, IDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var (key, value) in environment ?? new Dictionary<string, string>()) start.Environment[key] = value;
        using var process = Process.Start(start)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(120_000), $"{fileName} did not end.");
        return (process.ExitCode, standardOutput.Result + standardError.Result);
    }

    private void Git(params string[] arguments)
    {
        var (code, output) = Run("git",
            ["-c", "user.name=test", "-c", "user.email=test@example.com", "-c", "commit.gpgsign=false", .. arguments], _workspace);
        Assert.True(code == 0, $"git {string.Join(' ', arguments)} failed: {output}");
    }

    /// <summary>
    /// Stages <paramref name="files"/> as the next release's source: committed in the workspace for the fast release, packed
    /// as the sealed source archive for the production core. Returns the lines to run before the template's commands.
    /// </summary>
    private string StageRelease(string template, IReadOnlyDictionary<string, string> files)
    {
        _releaseNumber++;
        var source = template == Fast ? _workspace : Path.Combine(_root, "sealed-" + _releaseNumber);
        Directory.CreateDirectory(source);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source).Where(path => Path.GetFileName(path) is not (".git" or ".deploy-env.test")))
        {
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        foreach (var (relative, content) in files)
        {
            var file = Path.Combine(source, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        var prefix = new StringBuilder("printf 'DB_PASSWORD=secret\\n' > .deploy-env.test\nDEPLOY_ENV_FILE=\"$PWD/.deploy-env.test\"\nexport DEPLOY_ENV_FILE\n");
        if (template == Fast)
        {
            if (!Directory.Exists(Path.Combine(_workspace, ".git"))) Git("init", "-q");
            Git("add", "-A");
            Git("commit", "-q", "--allow-empty", "-m", $"release {_releaseNumber}");
        }
        else
        {
            prefix.Append("mkdir -p .pipeline-artifacts\n")
                .Append($"tar -czf .pipeline-artifacts/source.tar.gz -C \"{source.Replace('\\', '/')}\" .\n")
                .Append($"printf 'sealed-{_releaseNumber}\\n' > .pipeline-artifacts/source-commit\n");
        }
        return prefix.ToString();
    }

    private string Head() => Run("git", ["rev-parse", "HEAD"], _workspace).Output.Trim();

    private Dictionary<string, string> Environment(string template, string? composeFile = "compose.yaml")
    {
        var environment = new Dictionary<string, string>
        {
            ["COMPOSE_PROJECT"] = "atlas",
            ["DEPLOY_DIR"] = "../deploy",
            ["APPLICATION_CANDIDATE_VERSION"] = "1.2." + _releaseNumber
        };
        if (composeFile is not null) environment["COMPOSE_FILE"] = composeFile;
        if (template == Fast) environment["BUILD_SOURCEVERSION"] = Head();
        var shell = PosixShell();
        environment["PATH"] = _binaries + Path.PathSeparator + Path.GetDirectoryName(shell) + Path.PathSeparator
            + System.Environment.GetEnvironmentVariable("PATH");
        return environment;
    }

    /// <summary>Runs one release of <paramref name="template"/> over <paramref name="files"/>, then <paramref name="probe"/> in the same shell.</summary>
    private (int ExitCode, string Output) Release(
        string template, IReadOnlyDictionary<string, string> files, string probe = "", string? composeFile = "compose.yaml",
        Dictionary<string, string>? extraEnvironment = null)
    {
        var prefix = StageRelease(template, files);
        var environment = Environment(template, composeFile);
        foreach (var (key, value) in extraEnvironment ?? []) environment[key] = value;
        var script = prefix + CommandsOf(template) + "\n" + probe + "\n";
        var scriptFile = Path.Combine(_root, "script-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(scriptFile, script, new UTF8Encoding(false));
        return Run(PosixShell(), ["-eu", scriptFile], _workspace, environment);
    }

    private static Dictionary<string, string> Source(params string[] extraFiles)
    {
        var files = new Dictionary<string, string> { ["compose.yaml"] = "services: {}\n" };
        foreach (var file in extraFiles) files[file] = file;
        return files;
    }

    private string Pointer(string name)
    {
        var file = Path.Combine(_deployDirectory, ".release-" + name);
        return File.Exists(file) ? File.ReadAllText(file).Trim() : string.Empty;
    }

    private string ReleaseDirectory(string name) => Path.Combine(_deployDirectory, "releases", name);

    private List<string> DockerCalls() =>
        File.Exists(Path.Combine(_root, "docker-calls"))
            ? [.. File.ReadAllLines(Path.Combine(_root, "docker-calls")).Where(line => line.Length > 0)]
            : [];

    private static string CurrentDirectoryOf(string call) =>
        call[(call.IndexOf("cwd=", StringComparison.Ordinal) + 4)..call.IndexOf(" args=", StringComparison.Ordinal)];

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void AFileOfAPreviousRelease_IsNotInTheNextReleasesBuildDirectory(string template)
    {
        var (first, firstOutput) = Release(template, Source("src/Data/DbInitializer.cs", "src/Program.cs"));
        Assert.True(first == 0, firstOutput);
        var firstRelease = Pointer("current");

        var (second, secondOutput) = Release(template, Source("src/Infrastructure/DbInitializer.cs", "src/Program.cs"));

        Assert.True(second == 0, secondOutput);
        var secondRelease = Pointer("current");
        Assert.NotEqual(firstRelease, secondRelease);
        Assert.True(File.Exists(Path.Combine(ReleaseDirectory(secondRelease), "src", "Infrastructure", "DbInitializer.cs")));
        Assert.False(File.Exists(Path.Combine(ReleaseDirectory(secondRelease), "src", "Data", "DbInitializer.cs")),
            "the build directory of a release holds only the files of that release");
        // The previous release keeps its own sources, for a manual rollback.
        Assert.True(File.Exists(Path.Combine(ReleaseDirectory(firstRelease), "src", "Data", "DbInitializer.cs")));
        Assert.Equal(firstRelease, Pointer("previous"));
    }

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void TheComposeProjectNameStaysTheSame_WhileTheBuildDirectoryChanges(string template)
    {
        Assert.Equal(0, Release(template, Source("a.txt")).ExitCode);
        Assert.Equal(0, Release(template, Source("b.txt")).ExitCode);

        var calls = DockerCalls().Where(call => call.Contains(" args=compose ", StringComparison.Ordinal) && call.Contains(" -f ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(calls);
        Assert.All(calls, call => Assert.Contains(" -p atlas ", call, StringComparison.Ordinal));
        var upDirectories = calls.Where(call => call.Contains(" up ", StringComparison.Ordinal)).Select(CurrentDirectoryOf).ToList();
        Assert.Equal(2, upDirectories.Count);
        Assert.NotEqual(upDirectories[0], upDirectories[1]);
        Assert.All(upDirectories, directory => Assert.Contains("/releases/", directory, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void OnlyTheCurrentAndThePreviousReleaseAreKept(string template)
    {
        Assert.Equal(0, Release(template, Source("1.txt")).ExitCode);
        var first = Pointer("current");
        Assert.Equal(0, Release(template, Source("2.txt")).ExitCode);
        var second = Pointer("current");
        Assert.Equal(0, Release(template, Source("3.txt")).ExitCode);
        var third = Pointer("current");

        Assert.Equal(second, Pointer("previous"));
        var kept = Directory.GetDirectories(Path.Combine(_deployDirectory, "releases")).Select(path => Path.GetFileName(path)!).Order().ToList();
        Assert.Equal(new[] { second, third }.Order().ToList(), kept);
        Assert.DoesNotContain(first, kept);
    }

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void AFailedRelease_LeavesTheLastGoodOneAsCurrent_AndItsLeftoverIsRemovedByTheNextRelease(string template)
    {
        Assert.Equal(0, Release(template, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.WriteAllText(Path.Combine(_root, "fail-up"), "x");

        var (code, output) = Release(template, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains("did not", output, StringComparison.Ordinal);
        Assert.Equal(good, Pointer("current"));
        Assert.True(File.Exists(Path.Combine(ReleaseDirectory(good), "good.txt")), "the release that runs keeps its sources");
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_deployDirectory, "releases")).Length);

        File.Delete(Path.Combine(_root, "fail-up"));
        Assert.Equal(0, Release(template, Source("fixed.txt")).ExitCode);
        Assert.Equal(good, Pointer("previous"));
        Assert.Equal(2, Directory.GetDirectories(Path.Combine(_deployDirectory, "releases")).Length);
    }

    [Fact]
    public void AReplacementThatDoesNotStart_StartsThePreviousReleaseAgain_FromItsOwnDirectory()
    {
        // R-63: ats-deploy-prod 3867 replaced the running release with one that exited at start, and the site stayed down.
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"The previous release {good} was started again", output, StringComparison.Ordinal);
        var ups = DockerCalls().Where(call => call.Contains(" up ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, ups.Count);
        Assert.EndsWith("/releases/" + good, CurrentDirectoryOf(ups[^1]), StringComparison.Ordinal);
        Assert.Contains(" -p atlas ", ups[^1], StringComparison.Ordinal);
        // The release it restarts is shown with its own version, not the failed one's (1.2.2).
        Assert.EndsWith(" version=1.2.1", ups[^1], StringComparison.Ordinal);
        Assert.EndsWith(" version=1.2.2", ups[^2], StringComparison.Ordinal);
        Assert.Equal(good, Pointer("current"));
    }

    [Fact]
    public void APreviousReleaseWithoutReleaseInfo_IsStartedAgainWithTheRunsVersion_NotAnEmptyOne()
    {
        // A release deployed before the template wrote .release-info: its version is unknown, so the restart keeps the
        // run's environment instead of overriding APP_VERSION and SOURCE_COMMIT with empty strings, and says so.
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.Delete(Path.Combine(ReleaseDirectory(good), ".release-info"));
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"The previous release {good} has no recorded version", output, StringComparison.Ordinal);
        Assert.Contains($"The previous release {good} was started again", output, StringComparison.Ordinal);
        var ups = DockerCalls().Where(call => call.Contains(" up ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, ups.Count);
        Assert.EndsWith("/releases/" + good, CurrentDirectoryOf(ups[^1]), StringComparison.Ordinal);
        Assert.EndsWith(" version=1.2.2", ups[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void AReplacementThatDoesNotStart_WithTheRollbackOff_StartsNothingElse()
    {
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");

        var (code, output) = Release(Core, Source("bad.txt"), extraEnvironment: new() { ["APPLICATION_ROLLBACK_ENABLED"] = "false" });

        Assert.NotEqual(0, code);
        Assert.Contains("The rollback is off for this project", output, StringComparison.Ordinal);
        Assert.Equal(2, DockerCalls().Count(call => call.Contains(" up ", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheFirstReplacementThatDoesNotStart_HasNoPreviousReleaseToStart()
    {
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains("No previous release to start again", output, StringComparison.Ordinal);
        Assert.Single(DockerCalls(), call => call.Contains(" up ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void BindMountedRuntimeData_StaysOutsideTheBuildDirectory_AndSurvivesEveryRelease(string template)
    {
        File.WriteAllText(Path.Combine(_root, "binds"), "uploads\ndata/db\nnginx.conf\n");
        // What the earlier releases, extracted in DEPLOY_DIR itself, left there as runtime data.
        Directory.CreateDirectory(Path.Combine(_deployDirectory, "uploads"));
        File.WriteAllText(Path.Combine(_deployDirectory, "uploads", "legacy.txt"), "legacy");
        // And the manifest the former cleanup kept: it has no use any more.
        File.WriteAllText(Path.Combine(_deployDirectory, ".release-files"), "old\n");

        var probe = "echo \"PROBE-LEGACY=$(cat \"$BUILD_DIR/uploads/legacy.txt\")\"\n"
            + "echo \"PROBE-CONF=$(cat \"$BUILD_DIR/nginx.conf\")\"";
        var (first, firstOutput) = Release(template, Source("nginx.conf"), probe);

        Assert.True(first == 0, firstOutput);
        Assert.Contains("PROBE-LEGACY=legacy", firstOutput, StringComparison.Ordinal);
        Assert.Contains("PROBE-CONF=nginx.conf", firstOutput, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_deployDirectory, ".release-files")), "the manifest cleanup is replaced by the build directories");
        Assert.True(File.Exists(Path.Combine(_deployDirectory, "shared", "uploads", "legacy.txt")), "the earlier runtime data is moved, not copied or lost");
        Assert.False(Directory.Exists(Path.Combine(_deployDirectory, "uploads")));
        Assert.True(Directory.Exists(Path.Combine(_deployDirectory, "shared", "data", "db")));
        Assert.False(File.Exists(Path.Combine(_deployDirectory, "shared", "nginx.conf")), "a bind-mounted file the release holds is source");

        // The application writes data while it runs; two more releases follow, which prune the first one.
        File.WriteAllText(Path.Combine(_deployDirectory, "shared", "uploads", "runtime.txt"), "written while running");
        File.WriteAllText(Path.Combine(_deployDirectory, "shared", "data", "db", "pg.dat"), "database");
        var again = "echo \"PROBE-RUNTIME=$(cat \"$BUILD_DIR/uploads/runtime.txt\")\"\necho \"PROBE-DB=$(cat \"$BUILD_DIR/data/db/pg.dat\")\"";
        var (second, secondOutput) = Release(template, Source("nginx.conf", "extra.txt"), again);
        Assert.True(second == 0, secondOutput);
        Assert.Contains("PROBE-RUNTIME=written while running", secondOutput, StringComparison.Ordinal);
        Assert.Contains("PROBE-DB=database", secondOutput, StringComparison.Ordinal);
        var (third, thirdOutput) = Release(template, Source("nginx.conf", "extra2.txt"), again);
        Assert.True(third == 0, thirdOutput);
        Assert.Contains("PROBE-DB=database", thirdOutput, StringComparison.Ordinal);

        Assert.Equal("written while running", File.ReadAllText(Path.Combine(_deployDirectory, "shared", "uploads", "runtime.txt")));
        Assert.Equal("database", File.ReadAllText(Path.Combine(_deployDirectory, "shared", "data", "db", "pg.dat")));
        Assert.Equal("legacy", File.ReadAllText(Path.Combine(_deployDirectory, "shared", "uploads", "legacy.txt")));
    }

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void ABindMountOnANameTheDeploymentDirectoryReserves_IsRefused_BeforeAnythingStarts(string template)
    {
        File.WriteAllText(Path.Combine(_root, "binds"), "shared/data\n");

        var (code, output) = Release(template, Source());

        Assert.NotEqual(0, code);
        Assert.Contains("reserves", output, StringComparison.Ordinal);
        Assert.DoesNotContain(" up ", string.Join('\n', DockerCalls()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Fast)]
    [InlineData(Core)]
    public void TheRenderedEnvironmentFile_IsNeverCopiedIntoAReleaseDirectory(string template)
    {
        Assert.Equal(0, Release(template, Source("src/app.cs")).ExitCode);

        Assert.Empty(Directory.EnumerateFiles(_deployDirectory, ".deploy-env*", SearchOption.AllDirectories));
    }

    /// <summary>
    /// A stand-in for <c>curl</c> that answers every address with <paramref name="code"/> (000: no answer, exit 7), so the
    /// probe of the site is observed without any network. The addresses are zz- names that resolve nowhere.
    /// </summary>
    private Dictionary<string, string> SiteAnswering(string code)
    {
        var fakeCurl = Path.Combine(_binaries, "curl");
        File.WriteAllText(fakeCurl, $"#!/bin/sh\nprintf '%s' '{code}'\n[ '{code}' != 000 ] || exit 7\n", new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(fakeCurl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new() { ["PUBLIC_APP_URL"] = "https://zz-app.invalid", ["PUBLIC_API_URL"] = "https://zz-api.invalid" };
    }

    [Fact]
    public void ABuildThatFails_StopsNothing_AndSaysThePreviousReleaseStillServes()
    {
        // O-40, wordmorrow-deploy-prod 5090: the sealed source no longer restored (NU1903 as an error), the build failed
        // before anything was stopped, and the run said the site was down while the previous release still served.
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.WriteAllText(Path.Combine(_root, "fail-build"),
            "#12 4.2 /src/Api/Api.csproj : error NU1903: Warning As Error: Package 'Zz.Package' 1.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-zzzz [/src/Api/Api.csproj]\n");

        var (code, output) = Release(Core, Source("bad.txt"), extraEnvironment: SiteAnswering("200"));

        Assert.NotEqual(0, code);
        Assert.Contains($"nothing was stopped, the previous release {good} still serves", output, StringComparison.Ordinal);
        Assert.Contains("Probed: https://zz-app.invalid answers HTTP 200; https://zz-api.invalid answers HTTP 200;", output, StringComparison.Ordinal);
        Assert.Contains("ERROR restore: NU1903: Package 'Zz.Package' 1.0.0 has a known high severity vulnerability", output, StringComparison.Ordinal);
        Assert.Contains("launch a new candidate", output, StringComparison.Ordinal);
        Assert.DoesNotContain("down", output, StringComparison.Ordinal);
        // Only the first release was ever brought up: the failed one never reached `up`, and nothing was restarted.
        Assert.Single(DockerCalls(), call => call.Contains(" up ", StringComparison.Ordinal));
        Assert.Equal(good, Pointer("current"));
    }

    [Theory]
    [InlineData(Core)]
    [InlineData(Fast)]
    public void TheImagesAreBuilt_BeforeTheServicesAreReplaced_WhichDoNotBuildAgain(string template)
    {
        // O-41: the fast release builds first too, so a build that fails stops nothing.
        Assert.Equal(0, Release(template, Source("good.txt")).ExitCode);

        var calls = DockerCalls();
        var build = calls.FindIndex(call => call.Contains(" build", StringComparison.Ordinal) && !call.Contains(" up ", StringComparison.Ordinal));
        var up = calls.FindIndex(call => call.Contains(" up ", StringComparison.Ordinal));
        Assert.True(build >= 0 && build < up, string.Join('\n', calls));
        Assert.Contains(" --no-build ", calls[up], StringComparison.Ordinal);
    }

    [Fact]
    public void ARestartThatFailsToo_WhileTheSiteDoesNotAnswer_SaysTheSiteIsDown()
    {
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.WriteAllText(Path.Combine(_root, "fail-up"), "x");

        var (code, output) = Release(Core, Source("bad.txt"), extraEnvironment: SiteAnswering("000"));

        Assert.NotEqual(0, code);
        Assert.Contains($"The previous release {good} could not be started again either: the site is down (https://zz-app.invalid does not answer (HTTP 000);", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ARestartThatFails_WhileTheSiteStillAnswers_DoesNotSayItIsDown()
    {
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.WriteAllText(Path.Combine(_root, "fail-up"), "x");

        var (code, output) = Release(Core, Source("bad.txt"), extraEnvironment: SiteAnswering("200"));

        Assert.NotEqual(0, code);
        Assert.Contains($"The previous release {good} could not be started again by this run, yet the site answers", output, StringComparison.Ordinal);
        Assert.DoesNotContain("the site is down", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ARestartThatFailsToo_WithNothingToProbe_SaysTheSiteIsProbablyDown()
    {
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        File.WriteAllText(Path.Combine(_root, "fail-up"), "x");

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains("the site is probably down (not probed: no public address to probe", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Core)]
    [InlineData(Fast)]
    public void EveryRelease_RecordsTheCommitItRuns_AndTheServicesItBuilds(string template)
    {
        // O-41 (wordmorrow-qa 5098): a QA on the production server proves what production runs by this file; a release that
        // left none could only be attested by hand.
        File.WriteAllText(Path.Combine(_root, "services"), BuiltBackAndPulledDatabase);

        var (code, output) = Release(template, Source("good.txt"));

        Assert.True(code == 0, output);
        var info = File.ReadAllLines(Path.Combine(ReleaseDirectory(Pointer("current")), ".release-info"));
        Assert.Contains("SOURCE_COMMIT=" + (template == Fast ? Head() : "sealed-1"), info);
        Assert.Contains("BUILT_SERVICES=back ", info);
    }

    [Fact]
    public void AFastReleaseWhoseBuildFails_StopsNothing_AndNamesTheAdvisory()
    {
        Assert.Equal(0, Release(Fast, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        File.WriteAllText(Path.Combine(_root, "fail-build"),
            "#12 4.2 /src/Api/Api.csproj : error NU1903: Warning As Error: Package 'Zz.Package' 1.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-zzzz [/src/Api/Api.csproj]\n");

        var (code, output) = Release(Fast, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"nothing was stopped, the previous release {good} still serves", output, StringComparison.Ordinal);
        Assert.Contains("ERROR restore: NU1903: Package 'Zz.Package' 1.0.0 has a known high severity vulnerability", output, StringComparison.Ordinal);
        Assert.Single(DockerCalls(), call => call.Contains(" up ", StringComparison.Ordinal));
        Assert.Equal(good, Pointer("current"));
    }

    // O-41: what production runs, for the tests below. A service the Compose file builds (back, image name atlas-back as
    // Compose gives it), a pulled database, and a one-off container of back (docker compose run) on another image.
    private const string BuiltBackAndPulledDatabase = "services:\n  back:\n    build:\n      context: .\n  db:\n    image: postgres:18-alpine\n";

    private void Image(string reference, string id)
    {
        Directory.CreateDirectory(Path.Combine(_root, "images"));
        File.WriteAllText(Path.Combine(_root, "images", reference.Replace('/', '+').Replace(':', '=')), id);
    }

    private string? ImageId(string reference)
    {
        var file = Path.Combine(_root, "images", reference.Replace('/', '+').Replace(':', '='));
        return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
    }

    private void ProductionRuns(string services, string containers)
    {
        File.WriteAllText(Path.Combine(_root, "services"), services);
        File.WriteAllText(Path.Combine(_root, "containers"), containers);
        File.WriteAllText(Path.Combine(_root, "build-names"), "atlas-back\n");
        Image("atlas-back", "sha256:old-back");
        Image("postgres:18-alpine", "sha256:pg18");
    }

    [Fact]
    public void AReplacementThatDoesNotStart_StartsThePreviousReleaseFromTheImagesItRan_WithoutRebuildingItsSource()
    {
        // O-41: the previous release's sealed source no longer restores (an advisory published since). Restarting it with
        // --build would fail and leave the site down; its images, kept before the new release was built, start it.
        File.WriteAllText(Path.Combine(_root, "services"), BuiltBackAndPulledDatabase);
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        var goodDirectory = CurrentDirectoryOf(DockerCalls().Single(call => call.Contains(" up ", StringComparison.Ordinal)));
        ProductionRuns(BuiltBackAndPulledDatabase,
            "c1|back|False|sha256:old-back|atlas-back\nc2|db|False|sha256:pg18|postgres:18-alpine\nc3|back|True|sha256:one-off|atlas-back\n");
        File.WriteAllText(Path.Combine(_root, "unbuildable"), goodDirectory);
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");
        var callsBefore = DockerCalls().Count;

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"The previous release {good} starts from the images it ran", output, StringComparison.Ordinal);
        Assert.Contains($"The previous release {good} was started again", output, StringComparison.Ordinal);
        Assert.DoesNotContain("NU1903", output, StringComparison.Ordinal);
        var calls = DockerCalls().Skip(callsBefore).ToList();
        var restart = calls.Last(call => call.Contains(" up ", StringComparison.Ordinal));
        Assert.Equal(goodDirectory, CurrentDirectoryOf(restart));
        Assert.Contains(" up -d --no-build ", restart, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, call => CurrentDirectoryOf(call) == goodDirectory
            && (call.Contains(" build ", StringComparison.Ordinal) || call.Contains(" --build ", StringComparison.Ordinal)));
        // The new release's build moved atlas-back onto its own image; the restart gave the name back to the image the
        // previous release ran, which stays kept under the release's own tag.
        Assert.Equal("sha256:old-back", ImageId("atlas-back"));
        Assert.Equal("sha256:old-back", ImageId($"rollback-images/atlas/back:{good}"));
        // A pulled image (the database) answers to a host-wide name another project may use: it is neither kept nor
        // renamed back (verifier of O-41, point 3).
        Assert.Null(ImageId($"rollback-images/atlas/db:{good}"));
        Assert.DoesNotContain(DockerCalls(), call => call.Contains("args=tag ", StringComparison.Ordinal) && call.Contains("postgres", StringComparison.Ordinal));
        Assert.Equal(good, Pointer("current"));
    }

    [Fact]
    public void ARestartFromKeptImages_LeavesPulledImagesAlone_EvenWhenTheListNamesOne()
    {
        // Verifier of O-41, point 3: postgres:16-alpine is a host-wide name; renaming a kept image back to it could move
        // another project's tag. Only the services the previous release's Compose file builds (BUILT_SERVICES) are checked
        // and renamed back; a pulled image whose kept tag is missing never forces a rebuild.
        File.WriteAllText(Path.Combine(_root, "services"), BuiltBackAndPulledDatabase);
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        ProductionRuns(BuiltBackAndPulledDatabase, "c1|back|False|sha256:old-back|atlas-back\nc2|db|False|sha256:pg18|postgres:18-alpine\n");
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");
        // A list that names the pulled database (as one written before this rule would), whose kept tag no longer exists.
        var list = Path.Combine(ReleaseDirectory(good), ".release-images").Replace('\\', '/');
        File.WriteAllText(Path.Combine(_root, "on-failed-up"), $"printf 'db sha256:pg18 rollback-images/atlas/db:{good} postgres:18-alpine\\n' >> \"{list}\"\n");
        var callsBefore = DockerCalls().Count;

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"The previous release {good} starts from the images it ran", output, StringComparison.Ordinal);
        var calls = DockerCalls().Skip(callsBefore).ToList();
        Assert.Contains(" up -d --no-build ", calls.Last(call => call.Contains(" up ", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains(calls, call => call.Contains($"args=tag rollback-images/atlas/back:{good} atlas-back", StringComparison.Ordinal));
        Assert.DoesNotContain(calls, call => call.Contains("args=tag ", StringComparison.Ordinal) && call.Contains("postgres", StringComparison.Ordinal));
        Assert.Equal("sha256:pg18", ImageId("postgres:18-alpine"));
    }

    [Fact]
    public void APreviousReleaseWhoseImagesWereNotAllKept_IsRebuiltFromItsSource_AndTheLogSaysWhy()
    {
        // O-41: the worker its Compose file builds had no container to take its image from: the restart cannot start the
        // release from its images alone, so it rebuilds it, as before, and says why.
        var services = BuiltBackAndPulledDatabase + "  worker:\n    build:\n      context: .\n";
        File.WriteAllText(Path.Combine(_root, "services"), services);
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        ProductionRuns(services, "c1|back|False|sha256:old-back|atlas-back\nc2|db|False|sha256:pg18|postgres:18-alpine\n");
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"WARNING: the previous release {good} is rebuilt from its source in ", output, StringComparison.Ordinal);
        Assert.Contains("no image of its service worker was kept.", output, StringComparison.Ordinal);
        Assert.Contains($"The previous release {good} was started again", output, StringComparison.Ordinal);
        var restart = DockerCalls().Last(call => call.Contains(" up ", StringComparison.Ordinal));
        Assert.Contains(" up -d --build ", restart, StringComparison.Ordinal);
        // Nothing was given back its name: the kept images are not used when the release is rebuilt.
        Assert.DoesNotContain(DockerCalls(), call => call.Contains("args=tag rollback-images/", StringComparison.Ordinal));
        Assert.Equal("sha256:new", ImageId("atlas-back"));
    }

    [Fact]
    public void APreviousReleaseThatBuildsNoImage_StartsFromItsPulledImages_AndTheLogSaysNothingIsRebuilt()
    {
        // Verifier of O-41 (q41n, point 3): a release whose Compose file builds nothing (BUILT_SERVICES empty) has no image
        // to keep and nothing to rebuild. The log said "not kept" then "rebuilt from its source" and the restart ran
        // `up --build`: it now says the release builds no image and starts it with --no-build (Compose pulls a missing one).
        const string pulledOnly = "services:\n  db:\n    image: postgres:18-alpine\n";
        File.WriteAllText(Path.Combine(_root, "services"), pulledOnly);
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        Assert.Contains("BUILT_SERVICES=", File.ReadAllLines(Path.Combine(ReleaseDirectory(good), ".release-info")));
        ProductionRuns(pulledOnly, "c2|db|False|sha256:pg18|postgres:18-alpine\n");
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");
        var callsBefore = DockerCalls().Count;

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($">>> Release {good} builds no image of its own (BUILT_SERVICES is empty): no image to keep for a restart.", output, StringComparison.Ordinal);
        Assert.Contains($">>> The previous release {good} builds no image of its own (BUILT_SERVICES is empty): it starts from the images its Compose file pulls, nothing is rebuilt.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("are not kept for a restart", output, StringComparison.Ordinal);
        Assert.DoesNotContain("rebuilt from its source", output, StringComparison.Ordinal);
        Assert.Contains($"The previous release {good} was started again", output, StringComparison.Ordinal);
        var calls = DockerCalls().Skip(callsBefore).ToList();
        Assert.Contains(" up -d --no-build ", calls.Last(call => call.Contains(" up ", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.DoesNotContain(calls, call => call.Contains("args=tag ", StringComparison.Ordinal));
    }

    [Fact]
    public void AKeptImageRemovedSinceTheBuild_MakesTheRestartRebuild_AndTheLogSaysWhy()
    {
        File.WriteAllText(Path.Combine(_root, "services"), BuiltBackAndPulledDatabase);
        Assert.Equal(0, Release(Core, Source("good.txt")).ExitCode);
        var good = Pointer("current");
        ProductionRuns(BuiltBackAndPulledDatabase, "c1|back|False|sha256:old-back|atlas-back\nc2|db|False|sha256:pg18|postgres:18-alpine\n");
        File.WriteAllText(Path.Combine(_root, "fail-up-once"), "x");
        // Something removes the kept tag of back between the build and the restart (run by the stand-in when `up` fails).
        File.WriteAllText(Path.Combine(_root, "on-failed-up"), $"rm -f \"{_root.Replace('\\', '/')}/images/rollback-images+atlas+back={good}\"\n");

        var (code, output) = Release(Core, Source("bad.txt"));

        Assert.NotEqual(0, code);
        Assert.Contains($"the image kept for back (rollback-images/atlas/back:{good}, sha256:old-back) is no longer on this server.", output, StringComparison.Ordinal);
        Assert.Contains(" up -d --build ", DockerCalls().Last(call => call.Contains(" up ", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheImagesOfTheReleaseThatServedBeforeTheLastDeployment_StayKept()
    {
        File.WriteAllText(Path.Combine(_root, "services"), BuiltBackAndPulledDatabase);
        Assert.Equal(0, Release(Core, Source("1.txt")).ExitCode);
        var first = Pointer("current");
        ProductionRuns(BuiltBackAndPulledDatabase, "c1|back|False|sha256:old-back|atlas-back\nc2|db|False|sha256:pg18|postgres:18-alpine\n");
        // Kept by a deployment long ago, of a release that no longer serves; and another project's, never touched.
        Image("rollback-images/atlas/back:20200101000000-zzzzzz", "sha256:ancient");
        Image("rollback-images/atlasx/back:20200101000000-zzzzzz", "sha256:other-project");

        var (code, output) = Release(Core, Source("2.txt"));

        Assert.True(code == 0, output);
        Assert.Null(ImageId("rollback-images/atlas/back:20200101000000-zzzzzz"));
        Assert.Equal("sha256:other-project", ImageId("rollback-images/atlasx/back:20200101000000-zzzzzz"));
        Assert.Equal("sha256:old-back", ImageId($"rollback-images/atlas/back:{first}"));
        Assert.Equal(first, Pointer("previous"));
        Assert.Equal(
            [$"back sha256:old-back rollback-images/atlas/back:{first} atlas-back"],
            File.ReadAllLines(Path.Combine(ReleaseDirectory(first), ".release-images")));
    }
}
