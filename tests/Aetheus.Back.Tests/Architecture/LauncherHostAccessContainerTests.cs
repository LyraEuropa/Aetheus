// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Aetheus.Shared.Components.Git;
using Aetheus.Tests.Shared;

namespace Aetheus.Back.Tests.Architecture;

/// <summary>
/// The containers the launcher and its scripts start with host access (privileged, Docker socket) keep one name from
/// run to run: the container-risk alert remembers a container by its name, so a random or per-run name alerted at every
/// test run of a developer PC. The naming script is run for real in PowerShell, with a stand-in for <c>docker</c>: no
/// container is touched.
/// </summary>
public sealed class LauncherHostAccessContainerTests
{
    // One hashtable entry per existing container: its name, then its id, its state and its creation and end dates, what
    // the script asks `docker container inspect` for.
    private const string StubDocker = """
        $ErrorActionPreference = 'Stop'
        $global:containers = @{}
        $global:calls = [System.Collections.Generic.List[string]]::new()
        $global:created = 0
        function Get-Ago([int]$Seconds) { [DateTimeOffset]::UtcNow.AddSeconds(-$Seconds).ToString("yyyy-MM-dd'T'HH:mm:ss'.123456789Z'") }
        function Add-Container([string]$Name, [string]$Id, [string]$Status, [string]$Created, [string]$Finished = '0001-01-01T00:00:00Z') {
            $global:containers[$Name] = "$Id $Status $Created $Finished"
        }
        function docker {
            $global:calls.Add($args -join ' ')
            $global:LASTEXITCODE = 0
            switch ($args[0]) {
                'version' { return 'linux' }
                'info' { if ($args[-1] -like '*NCPU*') { return '4' } else { return "$(32GB)" } }
                'ps' { if ($args -contains '{{.Names}}') { return @($global:containers.Keys) } else { return } }
                'start' { if ($global:onStart) { & $global:onStart }; return }
                { $_ -in 'cp', 'volume' } { return }
                'container' {
                    if ($global:containers.ContainsKey($args[-1])) { return $global:containers[$args[-1]] }
                    $global:LASTEXITCODE = 1
                    return
                }
                'rm' {
                    $target = $args[-1]
                    $held = @($global:containers.Keys | Where-Object { $_ -eq $target -or $global:containers[$_].StartsWith("$target ") })
                    if ($held.Count -eq 0 -or $global:refuseRemoval) { $global:LASTEXITCODE = 1; return 'Error response from daemon: zz refused' }
                    $global:containers.Remove($held[0])
                    return $target
                }
            }
            $name = $args[2]
            if ($global:containers.ContainsKey($name)) {
                $global:LASTEXITCODE = 125
                return "docker: Error response from daemon: Conflict. The container name ""/$name"" is already in use by container ""zz""."
            }
            if ($name -eq 'zz-broken') { $global:LASTEXITCODE = 125; return 'docker: no such image' }
            $global:created++
            $id = '{0:x64}' -f $global:created
            Add-Container $name $id 'running' (Get-Ago 0)
            return $id
        }
        function Use-Name([string]$Base) { Use-HostAccessContainerName $Base { param($containerName) & docker run --name $containerName img } }
        """;

    private static string Script => Path.Combine(RepositoryScan.Root, "scripts", "host-access-container.ps1");

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TwoSuccessiveRuns_TakeTheSameName_AndARunningOneSendsTheNextRunToTheFollowingName()
    {
        var output = await RunAsync("""
            $first = Use-Name 'zz-kernel'
            $global:containers.Remove($first.Name)
            $second = Use-Name 'zz-kernel'
            $concurrent = Use-Name 'zz-kernel'
            "NAMES: $($first.Name) $($second.Name) $($concurrent.Name)"
            "REMOVED: $(@($global:calls -like 'rm *').Count)"
            """);

        Assert.Contains("NAMES: zz-kernel zz-kernel zz-kernel-2", output, StringComparison.Ordinal);
        Assert.Contains("REMOVED: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AStoppedLeftover_IsRemovedByItsId_WithoutForce_AndAFreshCreatedOneIsKept()
    {
        var output = await RunAsync("""
            Add-Container 'zz-exited' 'aa01' 'exited' (Get-Ago 9000) (Get-Ago 3600)
            Add-Container 'zz-dead' 'aa02' 'dead' (Get-Ago 9000) (Get-Ago 3600)
            Add-Container 'zz-abandoned' 'aa03' 'created' '2026-01-01T00:00:00.123456789Z'
            Add-Container 'zz-starting' 'aa04' 'created' (Get-Ago 0)
            "NAMES: $((@('zz-exited', 'zz-dead', 'zz-abandoned', 'zz-starting') | ForEach-Object { (Use-Name $_).Name }) -join ' ')"
            "REMOVED: $(@($global:calls -like 'rm *') -join ';')"
            """);

        Assert.Contains("NAMES: zz-exited zz-dead zz-abandoned zz-starting-2", output, StringComparison.Ordinal);
        Assert.Contains("REMOVED: rm aa01;rm aa02;rm aa03\n", output, StringComparison.Ordinal);
        Assert.Contains("Removed the stopped container 'zz-exited'", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AContainerThatHasJustStopped_StillBelongsToItsRun_AndTheNextRunTakesTheNextName()
    {
        var output = await RunAsync("""
            Add-Container 'zz-kernel' 'aa01' 'exited' (Get-Ago 9000) (Get-Ago 5)
            "NAME: $((Use-Name 'zz-kernel').Name)"
            "REMOVED: $(@($global:calls -like 'rm *').Count)"
            """);

        Assert.Contains("NAME: zz-kernel-2\n", output, StringComparison.Ordinal);
        Assert.Contains("REMOVED: 0", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ALeftoverDockerDoesNotRemove_IsSaid_AndNeverAnnouncedAsRemoved()
    {
        var output = await RunAsync("""
            Add-Container 'zz-kernel' 'aa01' 'exited' (Get-Ago 9000) (Get-Ago 3600)
            $global:refuseRemoval = $true
            "NAME: $((Use-Name 'zz-kernel').Name)"
            """);

        Assert.Contains("NAME: zz-kernel-2\n", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Removed", output, StringComparison.Ordinal);
        Assert.Matches(@"'zz-kernel' left by an earlier run was not removed \(exit 1\): .*zz refused", output);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public Task LinuxSuite_ActsOnItsOwnContainerById_WhenAnotherRunHoldsTheNameByThen() =>
        AssertActsOnItsOwnContainerAsync("linux-suite.ps1", "aetheus-linux-suite",
            "$linuxSuiteResultsRoot = $results; $null = Invoke-LinuxSuite -Suites 'Integration' -TestArgs ''");

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public Task VpsBench_ActsOnItsOwnContainerById_WhenAnotherRunHoldsTheNameByThen() =>
        AssertActsOnItsOwnContainerAsync("vps-bench.ps1", "aetheus-bench",
            "$benchResultsRoot = $results; $null = Invoke-VpsBenchIntegration @{ Cpus = 1; CpuSet = '0'; MemoryGb = 8; DatabaseMb = 2048 } '' -KeepCache");

    // The real function, up to its cleanup. While its container runs, the run loses the name to another one, as when a
    // second launcher starts between the end of the tests and the cleanup.
    [SupportedOSPlatform("windows")]
    private static async Task AssertActsOnItsOwnContainerAsync(string script, string prefix, string invocation)
    {
        var temporary = Directory.CreateTempSubdirectory("zz-host-access-").FullName;
        try
        {
            // The scripts pipe two `docker cp` through cmd, which looks docker up in the PATH. Only the one that writes into
            // the container is noted: both run at once and cannot share the file.
            await File.WriteAllTextAsync(Path.Combine(temporary, "docker.cmd"), "@if \"%2\"==\"-\" echo cmd %*>\"%~dp0cmd-calls.txt\"\r\n@exit /b 0\r\n", TestContext.Current.CancellationToken);
            var output = await RunAsync($$"""
                $env:PATH = '{{temporary}};' + $env:PATH
                $root = '{{RepositoryScan.Root}}'
                $results = '{{temporary}}\results'
                function Write-Step([string]$Text) { Write-Host $Text }
                . "$root\scripts\testcontainers-run-scope.ps1"
                . "$root\scripts\{{script}}"
                $global:onStart = {
                    $global:runner = @($global:containers.Keys | Where-Object { $_ -notlike '*-cli-*' })[0]
                    $global:own = ($global:containers[$global:runner] -split ' ')[0]
                    Add-Container $global:runner 'bb02' 'running' (Get-Ago 0)
                }
                {{invocation}}
                "OWN: $global:own"
                "HELD: $($global:containers[$global:runner] -split ' ' | Select-Object -First 1)"
                "PROCESS: $PID"
                $global:calls | Where-Object { $_ -match '^(create|cp|start|rm) ' } | ForEach-Object { "CALL: $_" }
                Get-Content -LiteralPath '{{temporary}}\cmd-calls.txt' | ForEach-Object { "CALL: $_" }
                """);

            var own = Regex.Match(output, "OWN: ([0-9a-f]{64})\n").Groups[1].Value;
            Assert.NotEmpty(own);
            Assert.Contains("HELD: bb02\n", output, StringComparison.Ordinal);
            Assert.Contains($"CALL: start -a {own}\n", output, StringComparison.Ordinal);
            Assert.Contains($"CALL: rm -f {own}\n", output, StringComparison.Ordinal);
            Assert.Equal(2, Regex.Count(output, $"CALL: cp .*{own}:"));
            Assert.Contains($"CALL: cmd cp - {own}:/usr/local/bin/", output, StringComparison.Ordinal);
            // The other container of the run is named after a run id that two launchers of the same second do not share.
            var process = Regex.Match(output, @"PROCESS: (\d+)").Groups[1].Value;
            Assert.Matches($@"CALL: create --name {prefix}-cli-\d{{10}}-{process} docker:cli\n", output);
        }
        finally
        {
            Directory.Delete(temporary, recursive: true);
        }
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task AnotherDockerFailureStopsAtTheFirstName_AndAFullSeriesIsReportedAsAFailure()
    {
        var output = await RunAsync("""
            $broken = Use-Name 'zz-broken'
            "BROKEN: $($broken.ExitCode) runs=$(@($global:calls -like 'run *').Count) $($broken.Lines -join ' ')"
            foreach ($slot in 1..9) { $null = Use-Name 'zz-full' }
            $full = Use-Name 'zz-full'
            "FULL: $($full.ExitCode) name=[$($full.Name)] $($full.Lines -join ' ')"
            """);

        Assert.Contains("BROKEN: 125 runs=1 docker: no such image", output, StringComparison.Ordinal);
        Assert.Contains("FULL: 125 name=[] The container names zz-full to zz-full-9 are all held", output, StringComparison.Ordinal);
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task EveryWorktreeOfAClone_HasTheSameId_AndAnotherCloneOfTheSameFolderNameItsOwn()
    {
        var root = Directory.CreateTempSubdirectory("zz-host-access-").FullName;
        try
        {
            var output = await RunAsync(CreateClones(root) + $$"""

                "MAIN: $(Get-RepositoryContainerId '{{root}}\one\Product')"
                "LINKED: $(Get-RepositoryContainerId '{{root}}\one\Product\.worktrees\ab12')"
                "CLONE: $(Get-RepositoryContainerId '{{root}}\two\Product')"
                """);

            var main = Regex.Match(output, @"MAIN: (product-[0-9a-f]{8})\b").Groups[1].Value;
            Assert.NotEmpty(main);
            Assert.Contains($"LINKED: {main}", output, StringComparison.Ordinal);
            Assert.Matches(@"CLONE: product-[0-9a-f]{8}\b", output);
            Assert.DoesNotContain($"CLONE: {main}", output, StringComparison.Ordinal);
        }
        finally
        {
            await DeleteAsync(root);
        }
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task ACheckoutGitCannotRead_IsAnError_AndAFolderWithoutGitIsItsOwnRepository()
    {
        var root = Directory.CreateTempSubdirectory("zz-host-access-").FullName;
        try
        {
            var output = await RunAsync($$"""
                $null = New-Item -ItemType Directory -Path '{{root}}\Broken', '{{root}}\Exported'
                Set-Content -LiteralPath '{{root}}\Broken\.git' -Value 'gitdir: C:/zz-nowhere/zz'
                try { "BROKEN: $(Get-RepositoryContainerId '{{root}}\Broken')" } catch { "ERROR: $($_.Exception.Message)" }
                "EXPORTED: $(Get-RepositoryContainerId '{{root}}\Exported')"
                """);

            Assert.DoesNotContain("BROKEN:", output, StringComparison.Ordinal);
            Assert.Matches(@"ERROR: The repository of .*Broken could not be read.*not a git repository", output);
            Assert.Matches(@"EXPORTED: exported-[0-9a-f]{8}\b", output);
        }
        finally
        {
            await DeleteAsync(root);
        }
    }

    [PlatformFact("windows")]
    [SupportedOSPlatform("windows")]
    public async Task TheFixtures_NeverWriteInTheRepositoryAGitHookDesignates()
    {
        var root = Directory.CreateTempSubdirectory("zz-host-access-").FullName;
        try
        {
            var hooking = Path.Combine(root, "zz-hooking");
            await RunAsync(CreateRepository(hooking));
            var state = $"git -C '{hooking}' rev-list --all --count; git -C '{hooking}' worktree list --porcelain; git -C '{hooking}' branch --list; git -C '{hooking}' config --local --list";
            var before = await RunAsync(state);
            Assert.StartsWith("1\n", before, StringComparison.Ordinal);

            await RunAsync(CreateClones(root), Path.Combine(hooking, ".git"));

            Assert.Equal(before, await RunAsync(state));
            Assert.Equal("1\n", await RunAsync($@"git -C '{root}\one\Product' rev-list --all --count"));
        }
        finally
        {
            await DeleteAsync(root);
        }
    }

    // A container started with the host's rights or with the Docker socket, in any spelling of a shell or PowerShell line.
    private const string HostAccess = @"(?<![\w-])--privileged(?![\w-])(?!=[""']?false\b)|/var/run/docker\.sock:/var/run/docker\.sock";

    [Theory]
    [InlineData("docker run --privileged img", true)]
    [InlineData("@(\"--privileged\", \"--cpus\")", true)]
    [InlineData("@('--privileged','--cpus')", true)]
    [InlineData("docker run --privileged=true img", true)]
    [InlineData("docker run '--privileged=true' img", true)]
    [InlineData("docker run \\\n  --privileged", true)]
    [InlineData("-v /var/run/docker.sock:/var/run/docker.sock", true)]
    [InlineData("docker run --privileged=false img", false)]
    [InlineData("docker run --privileged-looking img", false)]
    [InlineData("docker run --cpus 1 img", false)]
    public void HostAccess_IsRecognizedInEverySpelling(string line, bool expected) =>
        Assert.Equal(expected, Regex.IsMatch(line, HostAccess));

    [Fact]
    public void EveryScriptThatStartsAContainerWithHostAccess_NamesItThroughTheStableNames()
    {
        var scripts = RepositoryScan.Enumerate(Path.Combine(RepositoryScan.Root, "scripts"), "*.ps1")
            .Concat(RepositoryScan.Enumerate(Path.Combine(RepositoryScan.Root, "tests"), "*.sh"))
            .Select(path => (Name: Path.GetRelativePath(RepositoryScan.Root, path).Replace('\\', '/'), Text: File.ReadAllText(path)))
            .Where(script => Regex.IsMatch(script.Text, HostAccess))
            .ToList();

        string[] known =
        [
            "scripts/linux-suite.ps1", "scripts/vps-bench.ps1", "scripts/launch-core.ps1",
            "tests/mail-stack/run.sh", "tests/nightly-reboot/run.sh"
        ];
        Assert.Empty(known.Except(scripts.Select(script => script.Name)));
        var unnamed = scripts.Where(script => !Regex.IsMatch(script.Text, "Use-HostAccessContainerName |run_host_access_container "))
            .Select(script => script.Name);
        Assert.Empty(unnamed);
    }

    // Up to the first line that does not announce the next one (shell and PowerShell continuations, list separator).
    private const string RestOfCommand = @"(?:[^\r\n]*[\\`,][ \t]*\r?\n)*[^\r\n]*";

    // The images a script builds, then starts with host access, without --provenance=false. By default the build adds an
    // attestation that carries its date, so the image id changes at every build, even one served from the cache, and the
    // container-risk alert takes a known name with another image for another container.
    private static List<string> ImagesWithAChangingId(string script)
    {
        var hostAccess = string.Join('\n', Regex.Matches(script, $"(?:{HostAccess}){RestOfCommand}").Select(match => match.Value));
        return Regex.Matches(script, @"\bdocker (?:buildx )?build\b" + RestOfCommand)
            .Where(build => !Regex.IsMatch(build.Value, @"--provenance[= ]false\b"))
            .SelectMany(build => Regex.Matches(build.Value, @"(?:\s-t|\s--tag)[ =]""?([^\s""]+)").Select(match => match.Groups[1].Value))
            .Where(tag => hostAccess.Contains(tag, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    [Theory]
    [InlineData("docker build -q -t \"$tag\" .\nstart --privileged \\\n  --tmpfs /run \"$tag\"", 1)]
    [InlineData("docker build -q \\\n  -t \"$tag\" .\nstart --privileged \"$tag\"", 1)]
    [InlineData("& docker buildx build --tag=$image $root\n$list = @(\"--privileged\",\n  $image, \"bash\")", 1)]
    [InlineData("docker build -q --provenance=false -t \"$tag\" .\nstart --privileged \\\n  \"$tag\"", 0)]
    [InlineData("docker build -q -t \"$tag\" .\nstart --privileged other\ndocker run \"$tag\"", 0)]
    public void AnImageBuiltThenStartedWithHostAccess_IsRecognized(string script, int expected) =>
        Assert.Equal(expected, ImagesWithAChangingId(script).Count);

    [Fact]
    public void EveryImageAScriptBuildsThenStartsWithHostAccess_KeepsItsIdFromOneBuildToTheNext()
    {
        var changing = RepositoryScan.Enumerate(Path.Combine(RepositoryScan.Root, "scripts"), "*.ps1")
            .Concat(RepositoryScan.Enumerate(Path.Combine(RepositoryScan.Root, "tests"), "*.sh"))
            .SelectMany(path => ImagesWithAChangingId(File.ReadAllText(path)).Select(tag => $"{Path.GetFileName(Path.GetDirectoryName(path))}/{Path.GetFileName(path)}: {tag}"));

        Assert.Empty(changing);
    }

    private static string CreateRepository(string path) => $"""
        $null = New-Item -ItemType Directory -Path '{path}' -Force
        git -C '{path}' init -q
        git -C '{path}' -c user.name=zz -c user.email=zz@example.invalid -c commit.gpgsign=false commit -q --allow-empty -m zz

        """;

    private static string CreateClones(string root) =>
        CreateRepository($@"{root}\one\Product") + CreateRepository($@"{root}\two\Product")
        + $@"git -C '{root}\one\Product' worktree add -q '{root}\one\Product\.worktrees\ab12'";

    // git writes its objects read-only: -Force removes them.
    private static Task DeleteAsync(string root) => RunAsync($"Remove-Item -LiteralPath '{root}' -Recurse -Force");

    private static async Task<string> RunAsync(string body, string? hookGitDirectory = null)
    {
        var startInfo = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", $"{StubDocker}\n. '{Script}'\n{body}" })
            startInfo.ArgumentList.Add(argument);
        if (hookGitDirectory is not null) startInfo.Environment["GIT_DIR"] = hookGitDirectory;
        // WHY: a git hook exports the repository it runs for (GIT_DIR...): the git commands of these fixtures would write there.
        GitRepositoryEnvironment.Neutralize(startInfo.Environment);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        var output = (await stdout + await stderr).Replace("\r", string.Empty, StringComparison.Ordinal);
        Assert.True(process.ExitCode == 0, output);
        return output;
    }
}
