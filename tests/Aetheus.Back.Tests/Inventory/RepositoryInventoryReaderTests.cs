// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Aetheus.Back.Components.Analysis.DependencyUpdates;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Git.Events;
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.VulnerabilityWatch;
using Aetheus.Back.Services.DomainEvents;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Aetheus.Back.Tests.Inventory;

/// <summary>The coverage decision, over an in-memory file tree (a double of the repository, the real Git
/// reading is exercised by <c>ProjectInventoryIntegrationTests</c>).</summary>
public sealed class RepositoryInventoryReaderTests
{
    private const string NugetLock = """{"version":2,"dependencies":{"net10.0":{"Serilog":{"type":"Direct","resolved":"4.0.0"}}}}""";
    private const string NpmLock = """{"lockfileVersion":3,"packages":{"node_modules/a":{"version":"1.0.0"}}}""";

    private readonly VulnerabilityWatchOptions _options = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FileTree(Dictionary<string, string> files, params string[] links) : IProjectSourceReader
    {
        public List<string> Opened { get; } = [];

        /// <summary>The files listed by the tree whose content cannot be opened.</summary>
        public HashSet<string> Unopenable { get; } = [];

        public Task<ProjectSourceTree?> ReadTreeAsync(int repositoryId, string revision, CancellationToken ct) =>
            Task.FromResult<ProjectSourceTree?>(new ProjectSourceTree(
                "commit", [.. files.Select(file => new ProjectSourceFile(file.Key, "blob-" + file.Value.GetHashCode(StringComparison.Ordinal)))],
                [.. links.Select(link => new ProjectSourceFile(link, "commit-of-" + link))]));

        public Task<Stream?> OpenFileAsync(int repositoryId, string commitSha, string path, CancellationToken ct)
        {
            Opened.Add(path);
            if (Unopenable.Contains(path)) return Task.FromResult<Stream?>(null);
            return Task.FromResult<Stream?>(new MemoryStream(Encoding.UTF8.GetBytes(files[path])));
        }
    }

    private Task<RepositoryInventory?> ReadAsync(FileTree tree, string? fingerprint = null) =>
        new RepositoryInventoryReader(tree, Options.Create(_options), NullLogger<RepositoryInventoryReader>.Instance)
            .ReadAsync(1, "refs/heads/main", fingerprint, Ct);

    private Task<InventoryBuildResult> ResultAsync(Dictionary<string, string> files) =>
        ReadAsync(new FileTree(files)).ContinueWith(task => task.Result!.Result!, Ct, TaskContinuationOptions.None, TaskScheduler.Default);

    /// <summary>The lock file states what the project restores; the project file and the central file beside it are read for what they
    /// import only (R14-2 fifth verification), never for packages.</summary>
    [Fact]
    public async Task ADotnetRepositoryWithItsLockFiles_IsComplete_AndItsMsBuildFilesAreReadForTheirImportsOnly()
    {
        var tree = new FileTree(new Dictionary<string, string>
        {
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" Version="8.0.0" /></ItemGroup></Project>""",
            ["src/App/packages.lock.json"] = NugetLock,
            ["Directory.Packages.props"] = CentralProps(PinnedVersions)
        });

        var result = (await ReadAsync(tree))!.Result!;

        Assert.Equal(ProjectInventoryCoverage.Complete, result.Coverage);
        Assert.Equal("serilog", Assert.Single(result.Items).PackageName);
        Assert.Equal("src/App/packages.lock.json", result.Items[0].SourcePath);
        Assert.Equal(["Directory.Packages.props", "src/App/App.csproj", "src/App/packages.lock.json"], tree.Opened.Order(StringComparer.Ordinal));
    }

    /// <summary>R14-2: the NuGet audit proof (<see cref="NuGetAuditIntegrationFix.Proves"/>) over this inventory, taken as the one of develop
    /// at its head: a QA run of main reports Vuln.Pkg 1.0.0, which the advisory affects below 2.0.0.</summary>
    private static bool ProvesVulnPkgFixed(InventoryBuildResult result) =>
        NuGetAuditIntegrationFix.Proves(
            new DependencyUpdateAuditRun(1, 1, "App", 1, SourceRepositoryId: 1, BranchName: "main", IntegrationBranch: "develop"),
            new DependencyUpdateAuditAdvisory(Matched: true,
                [new DependencyUpdateAuditPackage("""[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"2.0.0"}]}]""", null, "2.0.0")]),
            "1.0.0",
            [
                new DependencyUpdateIntegrationInventory(1, "refs/heads/develop", "commit", result.Coverage, result.Reason,
                    [.. result.Items.Where(item => item.PackageName == "vuln.pkg").Select(item => new DependencyUpdateIntegrationItem(item.Version, item.IsDirect, item.SourcePath))])
            ]);

    private const string LockedVulnPkg = """{"version":2,"dependencies":{"net10.0":{"Vuln.Pkg":{"type":"Transitive","resolved":"2.0.0"}}}}""";

    /// <summary>Every project restored from its own lock file, every import inside the repository (a relative path, one from
    /// <c>$(MSBuildThisFileDirectory)</c>, the next Directory.Build.props up), the central file read for its imports only: the lock files
    /// state 2.0.0 everywhere, and the fix is proved. The control of the cases below that refuse it.</summary>
    [Fact]
    public async Task ARepositoryRestoredFromItsLockFilesWithImportsInside_ProvesTheFix()
    {
        var result = await ResultAsync(LockedRepository());

        Assert.Null(result.Reason);
        Assert.True(ProvesVulnPkgFixed(result));
    }

    private static Dictionary<string, string> LockedRepository() => new()
    {
        ["Directory.Packages.props"] = CentralProps(PinnedVersions),
        ["Directory.Build.props"] = """<Project><Import Project="$(MSBuildThisFileDirectory)build/common.props" /></Project>""",
        ["build/common.props"] = "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>",
        ["src/App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk"><Import Project="..\..\build\common.props" /><ItemGroup><PackageReference Include="Polly" /><ProjectReference Include="..\Lib\Lib.csproj" /></ItemGroup></Project>""",
        ["src/Lib/Lib.csproj"] = "<Project />",
        ["src/Lib/packages.Lib.lock.json"] = LockedVulnPkg,
        ["src/App/packages.lock.json"] = LockedVulnPkg,
        ["tests/Directory.Build.props"] = """<Project><Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" /></Project>""",
        ["tests/App.Tests/App.Tests.csproj"] = "<Project />",
        ["tests/App.Tests/packages.lock.json"] = LockedVulnPkg,
        ["App.sln"] = """
            Microsoft Visual Studio Solution File, Format Version 12.00
            Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "App", "src\App\App.csproj", "{11111111-1111-1111-1111-111111111111}"
            EndProject
            Project("{2150E333-8FDC-42A3-9474-1A3956D46DE8}") = "tests", "tests", "{22222222-2222-2222-2222-222222222222}"
            EndProject
            """,
        ["App.slnx"] = """<Solution><Folder Name="/tests/"><Project Path="tests/App.Tests/App.Tests.csproj" /></Folder><Project Path="src/App/App.csproj" /></Solution>""",
        ["filters/App.slnf"] = """{"solution":{"path":"..\\App.sln","projects":["src\\App\\App.csproj"]}}"""
    };

    /// <summary>R14-2 seventh verification (the verifier's probe r14aprobe7, P1 and P1b): <c>NuGetLockFilePath</c>, set by the project or by
    /// any MSBuild file it reads, makes NuGet use that file only and leave the lock file of the usual name as it was: that one may state
    /// 2.0.0 while 1.0.0 is restored. The property is a gap of .NET wherever it appears, and no proof.</summary>
    [Theory]
    [InlineData("src/App/App.csproj", """<Project><PropertyGroup><NuGetLockFilePath>locks/app.lock.json</NuGetLockFilePath></PropertyGroup></Project>""")]
    [InlineData("Directory.Build.props", """<Project><PropertyGroup><nugetlockfilepath>../../locks/$(MSBuildProjectName).lock.json</nugetlockfilepath></PropertyGroup></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="Again"><MSBuild Projects="x.csproj" Targets="Restore" Properties="NuGetLockFilePath=a.json" /></Target></Project>""")]
    [InlineData("Directory.Packages.props", """<Project><PropertyGroup><NuGetLockFilePath>locks/all.lock.json</NuGetLockFilePath></PropertyGroup></Project>""")]
    public async Task AnMsBuildFileThatMovesTheLockFile_IsAGapOfDotnet_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("lock-file-path-set:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 seventh verification (the verifier's probe, P3): a lock file without its <c>dependencies</c>, or with a package
    /// without a <c>resolved</c> version, says nothing of what its project restores: a gap of .NET, and no proof. One whose
    /// <c>dependencies</c> is not an object cannot be read at all, which says so too.</summary>
    [Theory]
    [InlineData("""{"version":1}""", "incomplete-lock-file:dotnet=1")]
    [InlineData("""{"version":1,"dependencies":{"net10.0":{"Vuln.Pkg":{"type":"Direct","requested":"[1.0.0, )"}}}}""", "incomplete-lock-file:dotnet=1")]
    [InlineData("""{"version":1,"dependencies":{"net10.0":{"Vuln.Pkg":{"type":"Transitive","resolved":""}}}}""", "incomplete-lock-file:dotnet=1")]
    [InlineData("""{"version":1,"dependencies":[]}""", "file-unreadable:dotnet=1")]
    public async Task ALockFileThatLeavesAVersionOut_IsAGapOfDotnet_AndRefusesTheProof(string lockFile, string gap)
    {
        var files = LockedRepository();
        files["tests/App.Tests/packages.lock.json"] = lockFile;

        var result = await ResultAsync(files);

        Assert.Contains(gap, result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>A project reference in a lock file has no version of its own: it leaves nothing out.</summary>
    [Fact]
    public async Task ALockFileWithAProjectReference_IsComplete()
    {
        var files = LockedRepository();
        files["tests/App.Tests/packages.lock.json"] = """{"version":2,"dependencies":{"net10.0":{"App":{"type":"Project"},"Vuln.Pkg":{"type":"Transitive","resolved":"2.0.0"}}}}""";

        var result = await ResultAsync(files);

        Assert.Null(result.Reason);
        Assert.True(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 seventh verification: a solution that names a project by an absolute, computed or outside path builds what the
    /// inventory cannot see: a gap of .NET, and no proof (the solutions of <see cref="LockedRepository"/>, inside, prove).</summary>
    [Theory]
    [InlineData("Other.sln", """Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Other", "..\Other\Other.csproj", "{33333333-3333-3333-3333-333333333333}" """)]
    [InlineData("Other.sln", """Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Other", "C:\acme\Other.csproj", "{33333333-3333-3333-3333-333333333333}" """)]
    [InlineData("build/Other.slnx", """<Solution><Project Path="../../outside/Other.csproj" /></Solution>""")]
    [InlineData("Other.slnx", """<Solution><Project Path="$(AcmeRoot)Other.csproj" /></Solution>""")]
    [InlineData("Other.slnf", """{"solution":{"path":"App.sln","projects":["..\\Other\\Other.csproj"]}}""")]
    [InlineData("Other.slnf", """{"solution":{"path":"/opt/acme/Acme.sln","projects":[]}}""")]
    public async Task ASolutionNamingAProjectOutsideTheRepository_IsAGapOfDotnet_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 sixth verification (the verifier's probe r14aprobe5): NuGet restores a project from its own
    /// <c>packages.&lt;project&gt;.lock.json</c> first, else from <c>packages.lock.json</c> when it is the single project of its folder, and
    /// finds a lock file by its exact name. A lock file beside two projects, one beside a project that has its own, one of no project, or
    /// one cased otherwise states what no build restores: a gap of .NET, the project without a lock file another one, and no proof.</summary>
    [Theory]
    [InlineData("A: two projects, one shared lock", "src/App/Tool.csproj", "src/App/packages.lock.json", "no-lock-file:dotnet=2")]
    [InlineData("B: the second project's own lock at 1.0.0", "src/App/Tool.csproj", "src/App/packages.Tool.lock.json", "lock-file-not-used:dotnet=1")]
    [InlineData("C: the project's own lock at 1.0.0 beside a stale shared one", "", "src/App/packages.App.lock.json", "lock-file-not-used:dotnet=1")]
    [InlineData("orphan: a project lock of no project", "", "src/App/packages.Gone.lock.json", "lock-file-not-used:dotnet=1")]
    [InlineData("case: a lock NuGet on Linux does not find", "", "src/App/Packages.App.lock.json", "lock-file-not-used:dotnet=1")]
    public async Task ALockFileNuGetDoesNotUseForTheProject_IsAGapOfDotnet_AndRefusesTheProof(string scenario, string project, string lockFile, string gap)
    {
        var files = LockedRepository();
        if (project.Length > 0) files[project] = """<Project><ItemGroup><PackageReference Include="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""";
        files[lockFile] = lockFile.EndsWith("packages.lock.json", StringComparison.Ordinal) ? LockedVulnPkg : LockedVulnPkg.Replace("2.0.0", "1.0.0", StringComparison.Ordinal);
        if (lockFile.EndsWith("packages.Tool.lock.json", StringComparison.Ordinal)) files[project] = "<Project />";

        var result = await ResultAsync(files);

        Assert.True(result.Reason?.Contains(gap, StringComparison.Ordinal), $"{scenario}: {result.Reason}");
        Assert.False(ProvesVulnPkgFixed(result), scenario);
    }

    /// <summary>R14-2 sixth verification: a lock file cased otherwise beside a project without one is no lock file of that project (NuGet on
    /// Linux does not find it): the project is restored without a lock file.</summary>
    [Fact]
    public async Task ALockFileCasedOtherwise_LeavesItsProjectWithoutALockFile()
    {
        var files = LockedRepository();
        files.Remove("src/App/packages.lock.json");
        files["src/App/PACKAGES.LOCK.JSON"] = LockedVulnPkg;

        var result = await ResultAsync(files);

        Assert.Contains("no-lock-file:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.Contains("lock-file-not-used:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 sixth verification: two projects of one folder, each restored from its own <c>packages.&lt;project&gt;.lock.json</c>
    /// at the fixed version (a name with spaces as NuGet writes it): both are locked, and the fix is proved.</summary>
    [Fact]
    public async Task TwoProjectsOfOneFolder_EachWithItsOwnLockFile_ProveTheFix()
    {
        var files = LockedRepository();
        files["src/App/packages.App.lock.json"] = LockedVulnPkg;
        files.Remove("src/App/packages.lock.json");
        files["src/App/My Tool.csproj"] = "<Project />";
        files["src/App/packages.My_Tool.lock.json"] = LockedVulnPkg;

        var result = await ResultAsync(files);

        Assert.Null(result.Reason);
        Assert.True(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 sixth verification (the verifier's probe): a submodule or a symbolic link is content the tree points to and the
    /// inventory never reads, and so is what a <c>.gitmodules</c> file declares: a gap of no technology, and no proof.</summary>
    [Theory]
    [InlineData("libs/shared", "")]
    [InlineData("src/Shared", "")]
    [InlineData("", ".gitmodules")]
    public async Task ALinkOfTheTree_IsAGapOfNoTechnology_AndRefusesTheProof(string link, string file)
    {
        var files = LockedRepository();
        if (file.Length > 0) files[file] = "[submodule \"libs/shared\"]\n\tpath = libs/shared\n\turl = https://example.invalid/shared.git\n";

        var result = (await ReadAsync(new FileTree(files, link.Length > 0 ? [link] : [])))!.Result!;

        Assert.Equal("linked-content-not-read=1", result.Reason);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 sixth verification: a project reference of an absolute, computed or outside path names a project the inventory cannot
    /// see, restored and built with its packages: a gap of .NET, and no proof (as for an import).</summary>
    [Theory]
    [InlineData("""<ProjectReference Include="/opt/acme/Acme.csproj" />""")]
    [InlineData("""<ProjectReference Include="C:\acme\Acme.csproj" />""")]
    [InlineData("""<ProjectReference Include="..\..\..\outside\Acme.csproj" />""")]
    [InlineData("""<ProjectReference Include="$(AcmeRoot)Acme.csproj" />""")]
    public async Task AProjectReferenceFromOutsideTheRepository_IsAGapOfDotnet_AndRefusesTheProof(string reference)
    {
        var files = LockedRepository();
        files["tests/App.Tests/App.Tests.csproj"] = $"""<Project><ItemGroup>{reference}</ItemGroup></Project>""";

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 fifth verification (the verifier's probe r14aprobe3): a project file of another kind than C#, F# or Visual Basic is
    /// built by MSBuild too, and was never read: its presence is a gap of .NET, and the fix is no longer proved.</summary>
    [Theory]
    [InlineData("build.proj")]
    [InlineData("db/Db.sqlproj")]
    [InlineData("web/Web.esproj")]
    public async Task AnMsBuildProjectOfAnotherKind_IsAGapOfDotnet_AndRefusesTheProof(string path)
    {
        var files = LockedRepository();
        files[path] = """<Project><ItemGroup><PackageReference Include="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""";

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 fifth verification (the verifier's probe): an import of an absolute path, of a computed path, or of a path that
    /// leaves the repository (a relative one above its root, the next Directory.Build.props up when the repository holds none above) brings
    /// what the inventory cannot read, from a project file or an imported file alike: a gap of .NET, and no proof.</summary>
    [Theory]
    [InlineData("Directory.Build.props", """<Project><Import Project="/etc/acme/build.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="C:\acme\build.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="..\outside.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="$(MSBuildThisFileDirectory)../outside.targets" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="$(AcmeRoot)build.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="build/versions.xml" /></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Import Project="../../../outside.props" /></Project>""")]
    [InlineData("Directory.Packages.props", """<Project><Import Project="/opt/pins.props" /></Project>""")]
    public async Task AnImportFromOutsideTheRepository_IsAGapOfDotnet_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 eighth verification (the verifier's probe r14averif9, V1): MSBuild imports the user file of a project
    /// (<c>App.csproj.user</c>) on its own, and real NuGet then honours a <c>NuGetLockFilePath</c> it sets. It is read as an imported file:
    /// the property, or an import from outside, is a gap of .NET, and no proof.</summary>
    [Theory]
    [InlineData("src/App/App.csproj.user", """<Project><PropertyGroup><NuGetLockFilePath>locks/app.lock.json</NuGetLockFilePath></PropertyGroup></Project>""", "lock-file-path-set:dotnet=1")]
    [InlineData("src/Lib/Lib.CSPROJ.USER", """<Project><PropertyGroup><NuGetLockFilePath>x.json</NuGetLockFilePath></PropertyGroup></Project>""", "lock-file-path-set:dotnet=1")]
    [InlineData("tests/App.Tests/App.Tests.csproj.user", """<Project><Import Project="/opt/acme/user.props" /></Project>""", "msbuild-file-not-read:dotnet=1")]
    [InlineData("src/App/App.csproj.user", """<Project><ItemGroup><ProjectReference Include="..\..\..\outside\Acme.csproj" /></ItemGroup></Project>""", "msbuild-file-not-read:dotnet=1")]
    public async Task AProjectUserFileThatMovesTheLockOrReadsOutside_IsAGapOfDotnet_AndRefusesTheProof(string path, string content, string gap)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains(gap, result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 eighth verification (V3): an <c>MSBuild</c> task restores or builds the projects it names, and a project reference
    /// brings its project in. A path that is absolute, computed, a list, or that leaves the repository names a project the inventory cannot
    /// see: a gap of .NET, and no proof. In an imported file, a relative path is taken from the project that imports it, so it must stay in
    /// the repository from its root (<c>../Lib/Lib.csproj</c> in the root's Directory.Build.props leaves it for a project at the root).</summary>
    [Theory]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X" BeforeTargets="Restore"><MSBuild Projects="../../outside/Other.csproj" Targets="Restore" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBuild Projects="/opt/acme/Other.csproj" Targets="Restore" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBuild Projects="C:\acme\Other.csproj" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBuild Projects="$(AcmeRoot)Other.csproj" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBuild Projects="@(AcmeProjects)" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBuild Projects="a.csproj;b.csproj" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBuild Targets="Restore" /></Target></Project>""")]
    [InlineData("build/common.props", """<Project><Target Name="X"><MSBuild Projects="../Other.csproj" /></Target></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Target Name="X"><MSBuild Projects="../../../outside/Other.csproj" /></Target></Project>""")]
    [InlineData("Directory.Build.props", """<Project><ItemGroup><ProjectReference Include="../Lib/Lib.csproj" /></ItemGroup></Project>""")]
    public async Task AnMsBuildTaskOrReferenceNamingAProjectOutside_IsAGapOfDotnet_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 eighth verification (V2 and V4): an import is read only when its file is in the tree; one generated at build time
    /// (<c>node_modules</c>, <c>obj</c>), absent, or named by a wildcard is not read. An SDK import names a file of the SDK: an absolute,
    /// computed or upward <c>Project</c> beside <c>Sdk=</c> brings a file the inventory cannot read. Both are a gap of .NET, and no proof.</summary>
    [Theory]
    [InlineData("src/App/App.csproj", """<Project><Import Project="../../node_modules/acme/build/acme.props" /></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Import Project="obj/App.csproj.generated.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="build/absent.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><Import Project="$(MSBuildThisFileDirectory)build/*.props" /></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Import Sdk="Microsoft.NET.Sdk" Project="/opt/acme/x.props" /></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Import Sdk="Microsoft.NET.Sdk" Project="C:\acme\x.props" /></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Import Sdk="Microsoft.NET.Sdk" Project="..\..\..\outside.props" /></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><Import Sdk="Microsoft.NET.Sdk" Project="$(AcmeRoot)x.props" /></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Import Sdk="Microsoft.NET.Sdk" /></Project>""")]
    public async Task AnImportNotInTheTreeOrBesideAnSdkFromOutside_IsAGapOfDotnet_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 r14c (the verifier's probe r14bverif, C12 and C15): MSBuild honours a <c>&lt;msbuild&gt;</c> task and a
    /// <c>&lt;projectreference&gt;</c> item in another case (task names and item types ignore case). The inventory matches every name
    /// whatever its case, on purpose, broader than MSBuild (an <c>&lt;IMPORT PROJECT&gt;</c> MSBuild would refuse is checked too): one that
    /// reads outside the repository, or an import absent from the tree, is the same gap of .NET as in the usual case, and no proof.</summary>
    [Theory]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><msbuild Projects="/opt/o.csproj" /></Target></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="X"><MSBUILD PROJECTS="../../outside/Other.csproj" /></Target></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><ItemGroup><projectreference Include="../../../out/O/O.csproj" /></ItemGroup></Project>""")]
    [InlineData("src/App/App.csproj", """<Project><ItemGroup><ProjectReference include="/opt/acme/Acme.csproj" /></ItemGroup></Project>""")]
    [InlineData("Directory.Build.props", """<Project><IMPORT PROJECT="/etc/acme/build.props" /></Project>""")]
    [InlineData("Directory.Build.props", """<Project><import project="build/absent.props" /></Project>""")]
    [InlineData("src/App/App.csproj.user", """<project><import project="../../../outside.props" /></project>""")]
    public async Task AnMsBuildNameInAnotherCase_IsReadAsMsBuildReadsIt_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("msbuild-file-not-read:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 r14c (orchestrator decision): NuGet downloads the package of a <c>PackageDownload</c> at restore and never states it
    /// in <c>packages.lock.json</c> (proved with NuGet of SDK 11.0.101 on a local feed). Wherever it appears, in any case, the lock files
    /// say nothing of that package: a gap of .NET, and no proof.</summary>
    [Theory]
    [InlineData("src/App/App.csproj", """<Project><ItemGroup><PackageReference Include="Polly" /><PackageDownload Include="Vuln.Pkg" Version="[1.0.0]" /></ItemGroup></Project>""")]
    [InlineData("Directory.Build.props", """<Project><ItemGroup><packagedownload include="Vuln.Pkg" version="[1.0.0]" /></ItemGroup></Project>""")]
    [InlineData("Directory.Build.targets", """<Project><ItemGroup Condition="'$(Ci)' == 'true'"><PACKAGEDOWNLOAD Include="Other.Tool" Version="[3.0.0]" /></ItemGroup></Project>""")]
    [InlineData("Directory.Packages.props", """<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include="Polly" Version="8.0.0" /><PackageDownload Include="Vuln.Pkg" Version="[1.0.0]" /></ItemGroup></Project>""")]
    [InlineData("src/App/App.csproj.user", """<Project><ItemGroup><PackageDownload Include="Vuln.Pkg" Version="[1.0.0]" /></ItemGroup></Project>""")]
    public async Task APackageDownload_IsAGapOfDotnet_AndRefusesTheProof(string path, string content)
    {
        var files = LockedRepository();
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains("package-download-not-locked:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 r14c, the control of the case above: a <c>GlobalPackageReference</c> is a package reference of every project, which
    /// NuGet states in each lock file as a direct package (proved with NuGet of SDK 11.0.101): it adds no gap, and the fix stays proved.</summary>
    [Fact]
    public async Task AGlobalPackageReference_IsStatedByTheLockFiles_AndKeepsTheProof()
    {
        var files = LockedRepository();
        files["Directory.Packages.props"] = CentralProps(PinnedVersions + """<GlobalPackageReference Include="Vuln.Pkg" Version="2.0.0" />""");

        var result = await ResultAsync(files);

        Assert.Null(result.Reason);
        Assert.True(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 r14c, the control of the case above: the same in-repository forms in another case (an import from
    /// <c>$(msbuildthisfiledirectory)</c>, an SDK import, a project reference, a task) add no gap, and the fix stays proved. Some of them
    /// MSBuild would refuse (a lowercase <c>import</c>); the control only shows that the broader matching adds no false gap.</summary>
    [Fact]
    public async Task InRepositoryMsBuildFormsInAnotherCase_KeepTheProof()
    {
        var files = LockedRepository();
        files["Directory.Build.props"] = """<project><import project="$(msbuildthisfiledirectory)build/common.props" /></project>""";
        files["Directory.Build.targets"] = """<project><target name="X"><msbuild projects="$(MSBUILDTHISFILEDIRECTORY)src/Lib/Lib.csproj" /></target></project>""";
        files["src/App/App.csproj"] = """
            <project>
              <import sdk="Microsoft.NET.Sdk" project="Sdk.props" />
              <IMPORT PROJECT="..\..\build\common.props" />
              <itemgroup><packagereference include="Polly" /><projectreference include="..\Lib\Lib.csproj" /></itemgroup>
              <import SDK="Microsoft.NET.Sdk" Project="Sdk.targets" />
            </project>
            """;

        var result = await ResultAsync(files);

        Assert.Null(result.Reason);
        Assert.True(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 eighth verification, the control of the three cases above: a user file of debug settings, an <c>MSBuild</c> task and
    /// a project reference that stay in the repository, an SDK import of a file of the SDK add no gap, and the fix stays proved.</summary>
    [Fact]
    public async Task AUserFileATaskAndAnSdkImportInsideTheRepository_KeepTheProof()
    {
        var files = LockedRepository();
        files["src/App/App.csproj.user"] = """<Project><PropertyGroup><ActiveDebugProfile>App</ActiveDebugProfile></PropertyGroup></Project>""";
        files["Directory.Build.targets"] = """<Project><Target Name="X"><MSBuild Projects="$(MSBuildThisFileDirectory)src/Lib/Lib.csproj" Targets="Build" /></Target></Project>""";
        files["src/App/App.csproj"] = """
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <Import Project="..\..\build\common.props" />
              <ItemGroup><PackageReference Include="Polly" /><ProjectReference Include="..\Lib\Lib.csproj" /></ItemGroup>
              <Target Name="Y"><MSBuild Projects="..\Lib\Lib.csproj" Targets="Build" /></Target>
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
            </Project>
            """;

        var result = await ResultAsync(files);

        Assert.Null(result.Reason);
        Assert.True(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 fifth verification (the verifier's probe): a package reference named by a property, a list or a wildcard names a
    /// package the inventory cannot tell; it is counted as such, and the central pin of 2.0.0 beside it proves nothing.</summary>
    [Theory]
    [InlineData("""<PackageReference Include="$(Pkg)" Version="1.0.0" />""")]
    [InlineData("""<PackageReference Include="Direct.Lib;Vuln.Pkg" Version="1.0.0" />""")]
    [InlineData("""<PackageReference Include="Vuln.*" Version="1.0.0" />""")]
    public async Task APackageReferenceNamedByAnythingButASingleId_IsAnUnresolvedName_AndRefusesTheProof(string reference)
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions),
            ["src/App/App.csproj"] = $"""<Project><ItemGroup>{reference}</ItemGroup></Project>"""
        });

        Assert.Contains("unresolved-package-name:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 fifth verification: spaces around an id are not part of it, so <c>" Vuln.Pkg "</c> at 1.0.0 is Vuln.Pkg at 1.0.0, and
    /// the fix is not proved.</summary>
    [Fact]
    public async Task APackageReferenceWithSpacesAroundItsId_IsThatPackage()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions),
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include=" Vuln.Pkg " VersionOverride="1.0.0" /></ItemGroup></Project>"""
        });

        Assert.Contains(result.Items, item => item.PackageName == "vuln.pkg" && item.Version == "1.0.0");
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 fifth verification (the verifier's probe): a central pin named by a list or a property names packages the inventory
    /// cannot tell; it is counted as such, never inventoried under that text.</summary>
    [Theory]
    [InlineData("""<PackageVersion Include="Direct.Lib;Vuln.Pkg" Version="1.0.0" />""")]
    [InlineData("""<PackageVersion Include="$(VulnName)" Version="1.0.0" />""")]
    public async Task ACentralPinNamedByAnythingButASingleId_IsAnUnresolvedName_AndRefusesTheProof(string pin)
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions + pin),
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Contains("unresolved-package-name:dotnet=1", result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Items, item => item.PackageName.Contains(';', StringComparison.Ordinal) || item.PackageName.Contains('$', StringComparison.Ordinal));
        Assert.False(ProvesVulnPkgFixed(result));
    }

    [Fact]
    public async Task AProjectFileWithoutALockFile_IsPartial_WithItsCentralVersions()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = """<Project><ItemGroup><PackageVersion Include="Polly" Version="8.0.0" /></ItemGroup></Project>""",
            ["src/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Equal(ProjectInventoryCoverage.Partial, result.Coverage);
        Assert.Equal("8.0.0", Assert.Single(result.Items).Version);
        Assert.Equal("no-lock-file:dotnet=1", result.Reason);
    }

    /// <summary>R14-2 (Wordmorrow): a transitive package pinned in Directory.Packages.props states the version that is restored; it used to
    /// be absent from the inventory, so a pinned fix could not be seen and an unpinned vulnerability could not be bumped.</summary>
    [Fact]
    public async Task ACentralTransitivePin_IsInventoried_WhenTransitivePinningIsOn_NotDirectAndFromTheProps()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = """
                <Project>
                  <PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="Polly" Version="8.0.0" />
                    <PackageVersion Include="Microsoft.Bcl.Cryptography" Version="11.0.1" />
                    <PackageVersion Include="Floating.Thing" Version="1.*" />
                  </ItemGroup>
                </Project>
                """,
            ["src/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Equal(["microsoft.bcl.cryptography", "polly"], result.Items.Select(item => item.PackageName).Order(StringComparer.Ordinal));
        var pin = result.Items.Single(item => item.PackageName == "microsoft.bcl.cryptography");
        Assert.Equal("11.0.1", pin.Version);
        Assert.False(pin.IsDirect);
        Assert.Equal("Directory.Packages.props", pin.SourcePath);
        Assert.True(result.Items.Single(item => item.PackageName == "polly").IsDirect);
    }

    private const string PinningProps = """
        <Project>
          <PropertyGroup>
            <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
            <CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>
          </PropertyGroup>
          <ItemGroup>
            <PackageVersion Include="Polly" Version="8.0.0" />
            <PackageVersion Include="Microsoft.Bcl.Cryptography" Version="11.0.1" />
          </ItemGroup>
        </Project>
        """;

    /// <summary>R14-2: an inventory stored before the central transitive pins were read (parser version 2) has the same manifests, hence
    /// would keep the same fingerprint and never be read again: the pin would stay absent and the false notice would go on.</summary>
    [Fact]
    public async Task AnInventoryStoredByTheParserVersionBeforeTheTransitivePins_IsReadAgain_AndGainsThePin()
    {
        var files = new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = PinningProps,
            ["src/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        };
        var tree = new FileTree(files);
        var stored = RepositoryInventoryReader.Fingerprint(
            RepositoryInventoryReader.Manifests((await tree.ReadTreeAsync(1, "refs/heads/main", Ct))!), parserVersion: "2");

        var read = await ReadAsync(tree, stored);

        Assert.NotEqual(stored, read!.Fingerprint);
        Assert.NotNull(read.Result);
        Assert.Contains(read.Result.Items, item => item.PackageName == "microsoft.bcl.cryptography" && item.Version == "11.0.1");
    }

    /// <summary>A condition decides at build time whether pinning is on; the inventory does not evaluate MSBuild conditions, so a
    /// conditional value counts as not on (as an unconditional false after it would).</summary>
    [Theory]
    [InlineData("""<PropertyGroup><CentralPackageTransitivePinningEnabled Condition="'$(Configuration)' == 'Release'">true</CentralPackageTransitivePinningEnabled></PropertyGroup>""")]
    [InlineData("""<PropertyGroup Condition="'$(OS)' == 'Windows_NT'"><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup>""")]
    [InlineData("""<PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup><PropertyGroup><CentralPackageTransitivePinningEnabled Condition="'$(Ci)' == 'true'">false</CentralPackageTransitivePinningEnabled></PropertyGroup>""")]
    [InlineData("""<PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled><CentralPackageTransitivePinningEnabled>false</CentralPackageTransitivePinningEnabled></PropertyGroup>""")]
    public async Task ACentralPin_IsNotInventoried_WhenTransitivePinningIsConditionalOrTurnedOffAgain(string properties)
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = $"""<Project>{properties}<ItemGroup><PackageVersion Include="Polly" Version="8.0.0" /><PackageVersion Include="Pinned" Version="1.0.0" /></ItemGroup></Project>""",
            ["src/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Equal("polly", Assert.Single(result.Items).PackageName);
    }

    /// <summary>R14-2 verification: the lock file states what its own project restored (11.0.0), not what the project restored without a lock
    /// file gets from the pin (11.0.1). Both versions are in the repository, so both are inventoried; the first version of 802f6228d kept the
    /// lock file's alone and hid the pinned one.</summary>
    [Fact]
    public async Task ACentralPinOfAPackageALockFileListsAtAnotherVersion_IsInventoriedBesideIt()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = PinningProps,
            ["src/Locked/Locked.csproj"] = "<Project />",
            ["src/Locked/packages.lock.json"] = """{"version":2,"dependencies":{"net10.0":{"Microsoft.Bcl.Cryptography":{"type":"Transitive","resolved":"11.0.0"}}}}""",
            ["src/Open/Open.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        var bcl = result.Items.Where(item => item.PackageName == "microsoft.bcl.cryptography").OrderBy(item => item.Version, StringComparer.Ordinal).ToList();
        Assert.Equal([("11.0.0", "src/Locked/packages.lock.json"), ("11.0.1", "Directory.Packages.props")],
            bcl.Select(item => (item.Version, item.SourcePath)));
        Assert.Single(result.Items, item => item.PackageName == "polly");
    }

    /// <summary>R14-2 verification (the verifier's probe): MSBuild imports only the nearest Directory.Packages.props, so the legacy folder
    /// restores Vuln.Pkg 1.0.0 whatever the root pins. Every pin of every file is inventoried, the vulnerable one included, and no pin
    /// proves the fix.</summary>
    [Fact]
    public async Task ANestedCentralFile_PinningAnOlderVersion_IsInventoriedToo_AndNoPinProvesTheFix()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps("""<PackageVersion Include="Vuln.Pkg" Version="2.0.0" />"""),
            ["legacy/Directory.Packages.props"] = CentralProps("""<PackageVersion Include="Vuln.Pkg" Version="1.0.0" />"""),
            ["src/App/App.csproj"] = "<Project />",
            ["legacy/Old/Old.csproj"] = """<Project><ItemGroup><PackageReference Include="Other" Version="3.0.0" /></ItemGroup></Project>"""
        });

        Assert.Equal([("1.0.0", "legacy/Directory.Packages.props"), ("2.0.0", "Directory.Packages.props")],
            result.Items.Where(item => item.PackageName == "vuln.pkg").OrderBy(item => item.Version, StringComparer.Ordinal)
                .Select(item => (item.Version, item.SourcePath)));
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>A central file that turns on central management and transitive pinning with the given extra content.</summary>
    private static string CentralProps(string versions, string properties = "<ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>") => $"""
        <Project>
          <PropertyGroup>{properties}<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup>
          <ItemGroup>{versions}</ItemGroup>
        </Project>
        """;

    private const string PinnedVersions = """<PackageVersion Include="Polly" Version="8.0.0" /><PackageVersion Include="Vuln.Pkg" Version="2.0.0" />""";

    /// <summary>R14-2 fifth verification (decision 2026-12-14): one central file pinning 2.0.0 for the only project, restored without a lock
    /// file, nothing else touching central management. The pin is inventoried, but a pin states what a file names, never what is restored:
    /// it alone never proves the fix (it did until 5c4e0ba87).</summary>
    [Fact]
    public async Task ACentralPinAlone_IsInventoried_ButNeverProvesTheFix()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions),
            ["Directory.Build.props"] = "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>",
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Equal("no-lock-file:dotnet=1", result.Reason);
        Assert.Contains(result.Items, item => item.PackageName == "vuln.pkg" && item.Version == "2.0.0" && !item.IsDirect);
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 verification: whatever may stop a central pin from reaching a project restored without a lock file (a nested central
    /// file, pinning or not, a project file or an imported MSBuild file that sets central management or pinning, or the import of the
    /// central file, a central file that does not itself turn central management on, a project outside the central file's folder, a
    /// conditional or updating pin, an import the inventory does not read) never lets the pins prove the fix: since 2026-12-14 no pin does.</summary>
    [Theory]
    [InlineData("legacy/Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Other" Version="3.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("src/App/App.csproj", """<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>false</CentralPackageTransitivePinningEnabled></PropertyGroup><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>""", "")]
    [InlineData("src/App/App.csproj", """<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageReference Include="Polly" Version="8.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("Directory.Build.props", """<Project><PropertyGroup><CentralPackageTransitivePinningEnabled>false</CentralPackageTransitivePinningEnabled></PropertyGroup></Project>""", "")]
    [InlineData("src/Directory.Build.targets", """<Project><PropertyGroup><ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally></PropertyGroup></Project>""", "")]
    [InlineData("build/common.props", """<Project><PropertyGroup><ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps></PropertyGroup></Project>""", "")]
    [InlineData("Directory.Build.props", """<Project><Import Project="build/versions.xml" /></Project>""", "")]
    [InlineData("Directory.Build.targets", """<Project><ItemGroup><PackageVersion Update="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("tools/Tool/Tool.csproj", """<Project><ItemGroup><PackageReference Include="Other" Version="3.0.0" /></ItemGroup></Project>""", "src")]
    [InlineData("docs/unrelated.txt", "", "no-management")]
    [InlineData("docs/unrelated.txt", "", "conditional-pin")]
    public async Task WhatMayStopACentralPinFromReachingAProject_NeverLetsThePinsProveTheFix(string path, string content, string variant)
    {
        var centralPath = variant == "src" ? "src/Directory.Packages.props" : "Directory.Packages.props";
        var central = variant switch
        {
            "no-management" => CentralProps(PinnedVersions, properties: string.Empty),
            "conditional-pin" => CentralProps(PinnedVersions + """<PackageVersion Include="Vuln.Pkg" Version="1.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />"""),
            _ => CentralProps(PinnedVersions)
        };
        var files = new Dictionary<string, string>
        {
            [centralPath] = central,
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        };
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.Contains(result.Items, item => item.PackageName == "vuln.pkg" && item.Version == "2.0.0");
        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>R14-2 fourth verification: a package reference of an imported file reaches every project (the verifier's probe:
    /// <c>VersionOverride="1.0.0"</c> brought the vulnerable version while the inventory showed 2.0.0 alone), and so does one in the central
    /// file, a global one, a package item set by a target, an SDK fetched from a package, an import of a computed path, an item definition.
    /// None of them is read; since 2026-12-14 the pin of 2.0.0 beside them proves nothing anyway.</summary>
    [Theory]
    [InlineData("Directory.Build.props", """<Project><ItemGroup><PackageReference Include="Vuln.Pkg" VersionOverride="1.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("Directory.Build.targets", """<Project><ItemGroup><PackageReference Include="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("Directory.Build.props", """<Project><ItemGroup><GlobalPackageReference Include="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("Directory.Build.props", """<Project><ItemDefinitionGroup><PackageReference><VersionOverride>1.0.0</VersionOverride></PackageReference></ItemDefinitionGroup></Project>""", "")]
    [InlineData("Directory.Build.targets", """<Project><Target Name="Add" BeforeTargets="CollectPackageReferences"><CreateItem Include="Vuln.Pkg"><Output TaskParameter="Include" ItemName="PackageReference" /></CreateItem></Target></Project>""", "")]
    [InlineData("Directory.Build.props", """<Project><Import Project="$(NuGetPackageRoot)acme/build/acme.props" /></Project>""", "")]
    [InlineData("Directory.Build.props", """<Project><Target Name="Again"><MSBuild Projects="$(MSBuildProjectFullPath)" Targets="Restore" Properties="CentralPackageTransitivePinningEnabled=false" /></Target></Project>""", "")]
    [InlineData("src/App/App.csproj", """<Project Sdk="Acme.Build.Sdk/1.0.0"><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>""", "")]
    [InlineData("src/App/App.csproj", """<Project><Target Name="Late"><ItemGroup><PackageReference Include="Vuln.Pkg" VersionOverride="1.0.0" /></ItemGroup></Target><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>""", "")]
    [InlineData("src/App/App.csproj", """<Project><ItemGroup><PackageReference Include="Polly" /><PackageReference Update="Vuln.Pkg" VersionOverride="1.0.0" /></ItemGroup></Project>""", "")]
    [InlineData("docs/unrelated.txt", "", """<PackageReference Include="Vuln.Pkg" VersionOverride="1.0.0" />""")]
    [InlineData("docs/unrelated.txt", "", """<GlobalPackageReference Include="Vuln.Pkg" Version="1.0.0" />""")]
    [InlineData("docs/unrelated.txt", "", """<PackageVersion Include="Floating.Pkg" Version="1.*" />""")]
    public async Task WhatAnImportedFileOrTheCentralFileMayAdd_NeverLetsThePinsProveTheFix(string path, string content, string centralExtra)
    {
        var files = new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions + centralExtra),
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        };
        files[path] = content;

        var result = await ResultAsync(files);

        Assert.False(ProvesVulnPkgFixed(result));
    }

    /// <summary>The usual shapes add no gap of their own: a Directory.Build.props of properties, a project reference to an analyzer, a target
    /// that runs a command, the import of the next Directory.Build.props up, the .NET SDK (Wordmorrow's files, R14-2).</summary>
    [Fact]
    public async Task TheUsualShapesOfImportedAndProjectFiles_AddNoGap()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions),
            ["Directory.Build.props"] = """
                <Project>
                  <PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
                  <ItemGroup Condition="'$(MSBuildProjectName)' != 'Analyzers'">
                    <ProjectReference Include="$(MSBuildThisFileDirectory)src\Analyzers\Analyzers.csproj" OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
                  </ItemGroup>
                  <Target Name="Hooks" BeforeTargets="Restore;CollectPackageReferences">
                    <Exec Command="git config --get core.hooksPath" ConsoleToMSBuild="true"><Output TaskParameter="ConsoleOutput" PropertyName="HooksPath" /></Exec>
                  </Target>
                </Project>
                """,
            ["tests/Directory.Build.props"] = """<Project><Import Project="$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', '$(MSBuildThisFileDirectory)../'))" /><ItemGroup><Using Include="Xunit" /></ItemGroup></Project>""",
            ["src/App/App.csproj"] = """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Equal("no-lock-file:dotnet=1", result.Reason);
    }

    /// <summary>R14-2 fourth verification: an MSBuild input that is not read is said, never hidden: a response file (it may pass
    /// <c>-p:CentralPackageTransitivePinningEnabled=false</c>), and a project or a central file in a folder of installed code (a vendored
    /// project is built too, at its own versions).</summary>
    [Theory]
    [InlineData("Directory.Build.rsp", "-p:CentralPackageTransitivePinningEnabled=false", "msbuild-file-not-read:dotnet=1")]
    [InlineData("src/App/MSBuild.rsp", "-p:ManagePackageVersionsCentrally=false", "msbuild-file-not-read:dotnet=1")]
    [InlineData("vendor/Lib/Lib.csproj", """<Project><ItemGroup><PackageReference Include="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""", "msbuild-file-not-read:dotnet=1")]
    [InlineData("vendor/Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Vuln.Pkg" Version="1.0.0" /></ItemGroup></Project>""", "msbuild-file-not-read:dotnet=1")]
    public async Task AnMsBuildInputThatIsNotRead_IsAGapOfDotnet(string path, string content, string gap)
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = CentralProps(PinnedVersions),
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>""",
            [path] = content
        });

        Assert.Contains(gap, result.Reason, StringComparison.Ordinal);
    }

    /// <summary>R14-2 fourth verification (the verifier's case G): a project without lock file that only names another project restores that
    /// project's packages, unpinned when it sits outside the central file's folder; it is a project without lock file, never a covered one.</summary>
    [Fact]
    public async Task AProjectWithoutLockFileThatOnlyReferencesProjects_IsAProjectWithoutLockFile()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["src/Directory.Packages.props"] = CentralProps(PinnedVersions),
            ["src/App/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>""",
            ["src/App/packages.lock.json"] = """{"version":2,"dependencies":{"net10.0":{"Vuln.Pkg":{"type":"CentralTransitive","resolved":"2.0.0"}}}}""",
            ["tools/Tool/Tool.csproj"] = """<Project><ItemGroup><ProjectReference Include="../../src/App/App.csproj" /></ItemGroup></Project>"""
        });

        Assert.Contains("no-lock-file:dotnet=1", result.Reason, StringComparison.Ordinal);
    }

    /// <summary>An imported MSBuild file states no package: a repository that only holds such files has no manifest.</summary>
    [Fact]
    public async Task ARepositoryWithOnlyImportedMsBuildFiles_HasNoManifest()
    {
        var result = await ResultAsync(new Dictionary<string, string> { ["Directory.Build.props"] = "<Project />" });

        Assert.Equal(ProjectInventoryCoverage.None, result.Coverage);
        Assert.Equal("no-recognized-manifest=1", result.Reason);
    }

    [Fact]
    public async Task APackageVersionNobodyReferences_IsNotInventoried_WithoutTransitivePinning()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Directory.Packages.props"] = """<Project><ItemGroup><PackageVersion Include="Polly" Version="8.0.0" /><PackageVersion Include="Unused" Version="1.0.0" /></ItemGroup></Project>""",
            ["src/App.csproj"] = """<Project><ItemGroup><PackageReference Include="Polly" /></ItemGroup></Project>"""
        });

        Assert.Equal("polly", Assert.Single(result.Items).PackageName);
    }

    [Fact]
    public async Task AWorkspaceMember_SharesTheLockFileOfTheRoot_AndItsNamesAreDirect()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = NpmLock,
            ["package.json"] = """{"workspaces":["web"]}""",
            ["web/package.json"] = """{"dependencies":{"a":"^1.0.0"},"engines":{"node":">=20"}}"""
        });

        Assert.Equal(ProjectInventoryCoverage.Complete, result.Coverage);
        Assert.True(result.Items.Single(item => item.PackageName == "a").IsDirect);
        Assert.Contains(result.Items, item => item is { Kind: ProjectInventoryItemKind.Runtime, PackageName: "nodejs" });
    }

    [Fact]
    public async Task APackageJsonWithoutALockFile_StatesNoVersion_AndIsNotCovered()
    {
        var result = await ResultAsync(new Dictionary<string, string> { ["package.json"] = """{"dependencies":{"a":"^1.0.0"}}""" });

        Assert.Equal(ProjectInventoryCoverage.None, result.Coverage);
        Assert.Empty(result.Items);
        Assert.Equal("no-lock-file:javascript=1", result.Reason);
    }

    [Fact]
    public async Task ComposerWithItsLock_IsComplete_AndKeepsTheRuntimeOfComposerJson()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["composer.json"] = """{"require":{"php":"^8.2","acme/lib":"^1.0"}}""",
            ["composer.lock"] = """{"packages":[{"name":"acme/lib","version":"1.4.0"}]}"""
        });

        Assert.Equal(ProjectInventoryCoverage.Complete, result.Coverage);
        Assert.True(result.Items.Single(item => item.PackageName == "acme/lib").IsDirect);
        Assert.Equal("^8.2", result.Items.Single(item => item.Kind == ProjectInventoryItemKind.Runtime).Version);
    }

    [Fact]
    public async Task ARealGemfileLock_IsRead_WithExactVersionsOfTheGemSection()
    {
        var gemfile = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "inventory", "Gemfile.lock.fixture"), Ct);

        var result = await ResultAsync(new Dictionary<string, string> { ["Gemfile.lock"] = gemfile });

        Assert.Equal(ProjectInventoryCoverage.Complete, result.Coverage);
        Assert.Null(result.Reason);
        var gems = result.Items.Where(item => item.Ecosystem == InventoryEcosystems.RubyGems)
            .Select(item => $"{item.PackageName}@{item.Version}").Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            ["actionpack@5.2.1", "crass@1.0.4", "loofah@2.2.0", "mini_portile2@2.4.0", "nokogiri@1.10.0", "rack@2.0.5"], gems);
        // The DEPENDENCIES section names what the Gemfile asked for; the rest came with it.
        Assert.Equal(
            ["loofah", "nokogiri", "rack"],
            result.Items.Where(item => item.IsDirect).Select(item => item.PackageName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AMalformedGemfileLock_NeverThrows_AndGivesNoPackage()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["Gemfile.lock"] = "GEM\n  specs:\n    ((((\n    rack\n    nokogiri ()\n    \0\0\n\t\tbroken (\n"
        });

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task ATechnologyRecognizedButNotRead_IsNamedInTheReason()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["src/App.csproj"] = "<Project />",
            ["src/packages.lock.json"] = NugetLock,
            ["tools/Gemfile.lock"] = "GEM",
            ["android/build.gradle"] = "plugins {}",
            ["scripts/pyproject.toml"] = "[project]"
        });

        Assert.Equal(ProjectInventoryCoverage.Partial, result.Coverage);
        Assert.Equal("technology-not-read:java=1, technology-not-read:python=1", result.Reason);
    }

    [Fact]
    public async Task ARepositoryOnlyWithAReadableTechnologyAbsent_IsNone_AndSaysWhy()
    {
        var result = await ResultAsync(new Dictionary<string, string> { ["README.md"] = "# Hello" });

        Assert.Equal(ProjectInventoryCoverage.None, result.Coverage);
        Assert.Equal("no-recognized-manifest=1", result.Reason);
    }

    [Fact]
    public async Task AManifestThatCannotBeParsed_MakesTheReadPartial_WithoutStoppingTheOthers()
    {
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["a/A.csproj"] = "<Project />",
            ["a/packages.lock.json"] = "{ not json",
            ["b/B.csproj"] = "<Project />",
            ["b/packages.lock.json"] = NugetLock
        });

        Assert.Equal(ProjectInventoryCoverage.Partial, result.Coverage);
        Assert.Single(result.Items);
        Assert.Equal("file-unreadable:dotnet=1", result.Reason);
    }

    [Fact]
    public async Task AManifestThatCannotBeOpened_NeverReadsAsAFileWithoutPackages()
    {
        var tree = new FileTree(new Dictionary<string, string>
        {
            ["Dockerfile"] = "FROM alpine:3.19",
            ["packages.lock.json"] = NugetLock
        });
        tree.Unopenable.Add("Dockerfile");

        var result = (await ReadAsync(tree))!.Result!;

        Assert.Equal(ProjectInventoryCoverage.Partial, result.Coverage);
        Assert.Single(result.Items);
        Assert.StartsWith("file-unreadable", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileOverItsLimit_IsNotParsed_AndSaysSo()
    {
        _options.MaxManifestBytes = 1024;
        var result = await ResultAsync(new Dictionary<string, string>
        {
            ["package-lock.json"] = new string(' ', 4096),
            ["b/B.csproj"] = "<Project />",
            ["b/packages.lock.json"] = NugetLock
        });

        Assert.Equal("file-too-large:javascript=1", result.Reason);
    }

    [Fact]
    public async Task MoreManifestsThanTheLimit_ReadsTheFirst_AndSaysSo()
    {
        _options.MaxManifestFiles = 2;
        var files = Enumerable.Range(0, 3).ToDictionary(index => $"p{index}/packages.lock.json", _ => NugetLock);
        foreach (var index in Enumerable.Range(0, 3)) files[$"p{index}/P{index}.csproj"] = "<Project />";

        var result = await ResultAsync(files);

        Assert.Equal("file-limit=1", result.Reason);
    }

    [Fact]
    public async Task AByteOrderMark_DoesNotBreakAJsonManifest()
    {
        var result = await ResultAsync(new Dictionary<string, string> { ["App.csproj"] = "<Project />", ["packages.lock.json"] = "﻿" + NugetLock });

        Assert.Equal(ProjectInventoryCoverage.Complete, result.Coverage);
    }

    [Fact]
    public async Task TheSameManifests_AreNotOpenedAgain_AndAnotherFileChangesNothing()
    {
        var files = new Dictionary<string, string> { ["packages.lock.json"] = NugetLock };
        var first = await ReadAsync(new FileTree(files));

        files["README.md"] = "another commit";
        var unchanged = new FileTree(files);
        var second = await ReadAsync(unchanged, first!.Fingerprint);
        files["packages.lock.json"] = NugetLock.Replace("4.0.0", "4.1.0", StringComparison.Ordinal);
        var third = await ReadAsync(new FileTree(files), first.Fingerprint);

        Assert.Null(second!.Result);
        Assert.Empty(unchanged.Opened);
        Assert.Equal("4.1.0", Assert.Single(third!.Result!.Items).Version);
    }

    [Fact]
    public async Task TheBranchHandler_AsksForARead_OnlyForTheDefaultBranch()
    {
        var trigger = Substitute.For<IProjectInventoryTrigger>();
        var handler = new GitBranchInventoryHandler(trigger);

        await handler.HandleAsync(Push("refs/heads/feature"), Ct);
        trigger.DidNotReceiveWithAnyArgs().Request(default);

        await handler.HandleAsync(Push("refs/heads/feature", "refs/heads/main"), Ct);
        await handler.HandleAsync(new GitBranchMovedEvent(7, 1, "s", "r", "main", "d", [new GitRefUpdate("refs/heads/main", "b", "a")]), Ct);
        trigger.Received(2).Request(7);
    }

    private static GitPushProcessedEvent Push(params string[] references) =>
        new(7, 1, "s", "r", "main", "d", [.. references.Select(reference => new GitRefUpdate(reference, "b", "a"))]);

    [Fact]
    public void TheTrigger_QueuesTheRead_OnlyWhenTheWatchIsOn()
    {
        var queue = Substitute.For<IBackgroundTaskQueue>();

        new ProjectInventoryTrigger(queue, Options.Create(new VulnerabilityWatchOptions { Enabled = false })).Request(7);
        queue.DidNotReceiveWithAnyArgs().Enqueue(default!);

        new ProjectInventoryTrigger(queue, Options.Create(new VulnerabilityWatchOptions { Enabled = true })).Request(7);
        queue.ReceivedWithAnyArgs(1).Enqueue(default!);
    }
}
