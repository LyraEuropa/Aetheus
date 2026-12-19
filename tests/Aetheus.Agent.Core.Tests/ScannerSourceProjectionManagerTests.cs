// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aetheus.Agent.Core.Tests;

public sealed class ScannerSourceProjectionManagerTests
{
    [Theory]
    [InlineData(".pipeline-artifacts/archive.tar")]
    [InlineData("src/App/bin/Release/App.dll")]
    [InlineData("src/App/obj/project.assets.json")]
    [InlineData("coverage/report.xml")]
    [InlineData("web/node_modules/pkg/index.js")]
    public void Projection_ExcludesGeneratedOutputs(string path)
    {
        Assert.True(ScannerSourceStager.ShouldExcludeFromProjection(path));
    }

    [Theory]
    [InlineData(".git/objects/ab/cdef")]
    [InlineData("src/App/App.cs")]
    [InlineData(".analysis-image/aetheus-back.tar")]
    [InlineData(".analysis-image/aetheus-front.tar")]
    public void Projection_KeepsGitAndRequiredSourceEvidence(string path)
    {
        Assert.False(ScannerSourceStager.ShouldExcludeFromProjection(path));
    }

    [Fact]
    public void DependencyAwareProjection_KeepsInstalledLockedPackages()
    {
        Assert.False(ScannerSourceStager.ShouldExcludeFromProjection(
            "node_modules/jscpd-linux-x64-musl/bin/jscpd",
            includeNodeModules: true));
    }

    [Fact]
    public async Task MultipleScannersReuseOneImmutableProjection_ThenCleanItOnce()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var work = Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName;
        try
        {
            var sourceFile = Path.Combine(source, "source.cs");
            await File.WriteAllTextAsync(sourceFile, "original", TestContext.Current.CancellationToken);
            var manager = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromMilliseconds(25));

            await using var first = await manager.AcquireAsync(
                42, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken);
            await using var second = await manager.AcquireAsync(
                42, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken);

            Assert.Equal(first.SourceDirectory, second.SourceDirectory);
            Assert.Equal(1, manager.StagingCount);
            await File.WriteAllTextAsync(sourceFile, "hostile-later-write", TestContext.Current.CancellationToken);
            Assert.Equal("original", await File.ReadAllTextAsync(
                Path.Combine(first.SourceDirectory, "source.cs"),
                TestContext.Current.CancellationToken));

            await first.DisposeAsync();
            Assert.True(Directory.Exists(first.SourceDirectory));
            await second.DisposeAsync();
            await WaitForAsync(() => manager.ActiveProjectionCount == 0, TimeSpan.FromSeconds(2));

            Assert.False(Directory.Exists(first.SourceDirectory));
            Assert.Equal(1, manager.StagingCount);
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task ScannerAcquiredAfterLastLease_RestagesPipelineWorkspace()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var work = Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName;
        try
        {
            var sourceFile = Path.Combine(source, "source.cs");
            await File.WriteAllTextAsync(sourceFile, "before-stage", TestContext.Current.CancellationToken);
            var manager = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromSeconds(30));

            string firstProjection;
            await using (var first = await manager.AcquireAsync(
                             42, source, work, includeLockedDependencies: false,
                             TestContext.Current.CancellationToken))
            {
                firstProjection = first.SourceDirectory;
                Assert.Equal("before-stage", await File.ReadAllTextAsync(
                    Path.Combine(first.SourceDirectory, "source.cs"),
                    TestContext.Current.CancellationToken));
            }

            await File.WriteAllTextAsync(sourceFile, "after-stage", TestContext.Current.CancellationToken);
            var imageDirectory = Directory.CreateDirectory(Path.Combine(source, ".analysis-image"));
            await File.WriteAllTextAsync(
                Path.Combine(imageDirectory.FullName, "source-commit"),
                "abcdef12",
                TestContext.Current.CancellationToken);

            await using var second = await manager.AcquireAsync(
                42, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken);

            Assert.Equal(firstProjection, second.SourceDirectory);
            Assert.Equal(2, manager.StagingCount);
            Assert.Equal("after-stage", await File.ReadAllTextAsync(
                Path.Combine(second.SourceDirectory, "source.cs"),
                TestContext.Current.CancellationToken));
            Assert.Equal("abcdef12", await File.ReadAllTextAsync(
                Path.Combine(second.SourceDirectory, ".analysis-image", "source-commit"),
                TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }

    [Fact]
    public async Task LockedDependencyScanner_ProjectsInstalledPackages()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var work = Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName;
        try
        {
            var packageDirectory = Directory.CreateDirectory(Path.Combine(source, "node_modules", "jscpd"));
            await File.WriteAllTextAsync(
                Path.Combine(packageDirectory.FullName, "package.json"),
                "{\"name\":\"jscpd\",\"version\":\"5.0.12\"}",
                TestContext.Current.CancellationToken);
            var nativeBinDirectory = Directory.CreateDirectory(Path.Combine(
                source,
                "node_modules",
                "jscpd-linux-x64-musl",
                "bin"));
            await File.WriteAllTextAsync(
                Path.Combine(nativeBinDirectory.FullName, "jscpd"),
                "native-binary",
                TestContext.Current.CancellationToken);
            var manager = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromSeconds(30));

            await using var lease = await manager.AcquireAsync(
                42, source, work, includeLockedDependencies: true, TestContext.Current.CancellationToken);

            Assert.True(File.Exists(Path.Combine(
                lease.SourceDirectory,
                "node_modules",
                "jscpd",
                "package.json")));
            Assert.True(File.Exists(Path.Combine(
                lease.SourceDirectory,
                "node_modules",
                "jscpd-linux-x64-musl",
                "bin",
                "jscpd")));
        }
        finally
        {
            if (Directory.Exists(source)) Directory.Delete(source, recursive: true);
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>aetheus-security run 5194: on Windows git marks <c>.git/objects/pack/*.idx</c> and <c>*.pack</c>
    /// read-only, the projection copied that attribute, and the refresh of a later scanner wave died on
    /// <c>Directory.Delete</c> with UnauthorizedAccessException, failing every scanner of the wave.</summary>
    [Fact]
    public async Task ScannerAfterLastLease_RestagesAProjectionHoldingReadOnlyGitPacks()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var work = Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName;
        try
        {
            var pack = ReadOnlyGitPack(source);
            var manager = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromSeconds(30));

            await using (var first = await manager.AcquireAsync(
                             42, source, work, includeLockedDependencies: false,
                             TestContext.Current.CancellationToken))
            {
                Assert.True(File.Exists(Path.Combine(first.SourceDirectory, Path.GetRelativePath(source, pack))));
            }

            await using var second = await manager.AcquireAsync(
                42, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken);

            Assert.Equal(2, manager.StagingCount);
            Assert.True(File.Exists(Path.Combine(second.SourceDirectory, Path.GetRelativePath(source, pack))));
        }
        finally
        {
            DeleteTree(source);
            DeleteTree(work);
        }
    }

    [Fact]
    public async Task IdleCleanup_RemovesAProjectionHoldingReadOnlyGitPacks()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var work = Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName;
        try
        {
            ReadOnlyGitPack(source);
            var manager = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromMilliseconds(25));

            var lease = await manager.AcquireAsync(
                42, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken);
            var projection = lease.SourceDirectory;
            await lease.DisposeAsync();
            await WaitForAsync(() => manager.ActiveProjectionCount == 0, TimeSpan.FromSeconds(2));

            Assert.False(Directory.Exists(projection));
        }
        finally
        {
            DeleteTree(source);
            DeleteTree(work);
        }
    }

    /// <summary>A projection left by an agent that copied the read-only attribute (before this fix) is still
    /// replaced, and its read-only files are deleted, never kept.</summary>
    [Fact]
    public async Task LeftoverProjectionWithReadOnlyFiles_IsReplaced()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var work = Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "source.cs"), "current", TestContext.Current.CancellationToken);
            var manager = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromSeconds(30));
            string projection;
            await using (var probe = await manager.AcquireAsync(
                             7, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken))
                projection = probe.SourceDirectory;
            var leftover = ReadOnlyGitPack(projection);

            var fresh = new ScannerSourceProjectionManager(NullLogger.Instance, TimeSpan.FromSeconds(30));
            await using var lease = await fresh.AcquireAsync(
                7, source, work, includeLockedDependencies: false, TestContext.Current.CancellationToken);

            Assert.Equal(projection, lease.SourceDirectory);
            Assert.False(File.Exists(leftover));
            Assert.Equal("current", await File.ReadAllTextAsync(
                Path.Combine(lease.SourceDirectory, "source.cs"), TestContext.Current.CancellationToken));
        }
        finally
        {
            DeleteTree(source);
            DeleteTree(work);
        }
    }

    [Fact]
    public void StagedCopy_DoesNotKeepTheReadOnlyAttribute()
    {
        var source = Directory.CreateTempSubdirectory("aetheus-projection-source-").FullName;
        var destination = Path.Combine(Directory.CreateTempSubdirectory("aetheus-projection-work-").FullName, "projection");
        try
        {
            var pack = ReadOnlyGitPack(source);

            ScannerSourceStager.StageSourceTree(source, destination, NullLogger.Instance, useHardLinks: false);

            var copy = Path.Combine(destination, Path.GetRelativePath(source, pack));
            Assert.Equal(0, (int)(File.GetAttributes(copy) & FileAttributes.ReadOnly));
            Assert.NotEqual(0, (int)(File.GetAttributes(pack) & FileAttributes.ReadOnly));
        }
        finally
        {
            DeleteTree(source);
            DeleteTree(Path.GetDirectoryName(destination)!);
        }
    }

    [Fact]
    public void DeleteTree_RemovesReadOnlyFilesButNeverFollowsALinkOutOfTheTree()
    {
        var outside = Directory.CreateTempSubdirectory("zz-aetheus-projection-outside-").FullName;
        var tree = Directory.CreateTempSubdirectory("zz-aetheus-projection-tree-").FullName;
        try
        {
            var kept = Path.Combine(outside, "kept.txt");
            File.WriteAllText(kept, "outside");
            File.SetAttributes(kept, FileAttributes.ReadOnly);
            ReadOnlyGitPack(tree);
            CreateDirectoryLink(Path.Combine(tree, "link"), outside);

            ScannerSourceStager.DeleteTree(tree);

            Assert.False(Directory.Exists(tree));
            Assert.True(File.Exists(kept));
            Assert.NotEqual(0, (int)(File.GetAttributes(kept) & FileAttributes.ReadOnly));
        }
        finally
        {
            DeleteTree(outside);
            DeleteTree(tree);
        }
    }

    /// <summary>A projection root that is itself a link (a junction on Windows) is removed as a link: its
    /// target keeps its files and their read-only attribute.</summary>
    [Fact]
    public void DeleteTree_OnARootLink_RemovesOnlyTheLink()
    {
        var outside = Directory.CreateTempSubdirectory("zz-aetheus-projection-outside-").FullName;
        var parent = Directory.CreateTempSubdirectory("zz-aetheus-projection-parent-").FullName;
        try
        {
            var kept = Path.Combine(outside, "kept.txt");
            File.WriteAllText(kept, "outside");
            File.SetAttributes(kept, FileAttributes.ReadOnly);
            var root = Path.Combine(parent, "zz-root-link");
            CreateDirectoryLink(root, outside);

            ScannerSourceStager.DeleteTree(root);

            Assert.False(Directory.Exists(root));
            Assert.True(File.Exists(kept));
            Assert.NotEqual(0, (int)(File.GetAttributes(kept) & FileAttributes.ReadOnly));
        }
        finally
        {
            var root = Path.Combine(parent, "zz-root-link");
            if (Directory.Exists(root))
                Directory.Delete(root);
            DeleteTree(outside);
            DeleteTree(parent);
        }
    }

    /// <summary>A directory link: a symbolic link, or on Windows without the symbolic-link privilege a junction
    /// (<c>mklink /J</c>, which needs none), so the link case always runs.</summary>
    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var mklink = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "/d", "/c", "mklink", "/J", link, target })
            mklink.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(mklink)!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.NotEqual(0, (int)(File.GetAttributes(link) & FileAttributes.ReparsePoint));
    }

    private static string ReadOnlyGitPack(string root)
    {
        var packDirectory = Directory.CreateDirectory(Path.Combine(root, ".git", "objects", "pack"));
        var index = Path.Combine(packDirectory.FullName, "pack-33fc678bbbb9e5c70d5ce599f3d5bbe69173feed.idx");
        File.WriteAllText(index, "index");
        File.SetAttributes(index, FileAttributes.ReadOnly);
        return index;
    }

    private static void DeleteTree(string directory)
    {
        if (!Directory.Exists(directory))
            return;
        var enumeration = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var file in Directory.EnumerateFiles(directory, "*", enumeration))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(directory, recursive: true);
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Projection cleanup did not complete in time.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}
