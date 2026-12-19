// SPDX-License-Identifier: EUPL-1.2
using System.Text;
using Aetheus.Back.Components.Analysis;
using Aetheus.Back.Components.Analysis.DependencyBump;
using Aetheus.Back.Components.Git;
using Aetheus.Back.Components.Inventory;
using Aetheus.Back.Components.PackageFeeds;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;

namespace Aetheus.Back.Tests.Analysis;

/// <summary>
/// R-98 (user decision 2026-12-09): a .NET image bumped to a new patch moves, in the same edit set, the packages of its servicing train
/// that nuget.org publishes at that patch, the runtime MSBuild properties and the <c>dotnet-ef</c> tool; third-party packages never move,
/// an unpublished version is never written, and lock files are named for <c>dotnet restore</c>. The plans are the real
/// <see cref="DependencyBumper"/> over a sample repository tree; the registry is a double (<see cref="IPackageVersionResolver"/>), so these
/// tests prove what is done with its answer, not a real call to nuget.org.
/// </summary>
public sealed class DependencyBumpDotnetServicingTests : IDisposable
{
    private const string Aspnet = "mcr.microsoft.com/dotnet/aspnet";

    private const string CentralPackages =
        "<Project>\r\n"
        + "  <ItemGroup>\r\n"
        + "    <PackageVersion Include=\"Microsoft.AspNetCore.OpenApi\" Version=\"11.0.0\" />\r\n"
        + "    <PackageVersion Include=\"Microsoft.EntityFrameworkCore.Design\" Version=\"11.0.0\" />\r\n"
        + "    <PackageVersion Include=\"Microsoft.Extensions.Http.Resilience\" Version=\"11.0.0\" />\r\n"
        + "    <PackageVersion Include=\"Npgsql.EntityFrameworkCore.PostgreSQL\" Version=\"11.0.0\" />\r\n"
        + "    <PackageVersion Include=\"Microsoft.Extensions.Hosting\" Version=\"10.0.5\" />\r\n"
        + "  </ItemGroup>\r\n"
        + "</Project>\r\n";

    private const string BuildProps =
        "<Project>\n"
        + "  <PropertyGroup>\n"
        + "    <AetheusRuntimeImageVersion>11.0.0</AetheusRuntimeImageVersion>\n"
        + "    <!-- follows the SDK floor, not the image -->\n"
        + "    <AetheusLinkerPackVersion>11.0.0</AetheusLinkerPackVersion>\n"
        + "  </PropertyGroup>\n"
        + "</Project>\n";

    private const string Dockerfile =
        "FROM mcr.microsoft.com/dotnet/sdk:11.0.100 AS build\n"
        + "RUN dotnet tool install --global dotnet-ef --version 11.0.0\n"
        + "FROM mcr.microsoft.com/dotnet/aspnet:11.0.0 AS runtime\n";

    private const string ToolManifest =
        "{\n  \"version\": 1,\n  \"isRoot\": true,\n  \"tools\": {\n    \"dotnet-ef\": {\n      \"version\": \"11.0.0\",\n      \"commands\": [\"dotnet-ef\"]\n    }\n  }\n}\n";

    private const string Project = "<Project Sdk=\"Microsoft.NET.Sdk.Web\">\n  <ItemGroup>\n    <PackageReference Include=\"Microsoft.AspNetCore.OpenApi\" />\n  </ItemGroup>\n</Project>\n";

    private readonly MemoryCache _cache = new(new MemoryCacheOptions());

    public void Dispose() => _cache.Dispose();

    private static Dictionary<string, string> Repository() => new(StringComparer.Ordinal)
    {
        ["Directory.Packages.props"] = CentralPackages,
        ["Directory.Build.props"] = BuildProps,
        ["deploy/Dockerfile.back"] = Dockerfile,
        [".config/dotnet-tools.json"] = ToolManifest,
        ["src/App/App.csproj"] = Project,
        ["src/App/packages.lock.json"] = string.Empty
    };

    private static DependencyBumpRequest AspnetBump(string from = "11.0.0", string to = "11.0.1") =>
        new("docker", Aspnet, from, to, "deploy/Dockerfile.back");

    private static DotnetServicingFeed Feed(string[] published, string[]? unanswered = null) =>
        new(new HashSet<string>(published, StringComparer.OrdinalIgnoreCase), new HashSet<string>(unanswered ?? [], StringComparer.OrdinalIgnoreCase));

    private static string EditOf(DependencyBumpResult result, string path) => Assert.Single(result.Edits, edit => edit.Path == path).Content;

    [Fact]
    public void TheServicingPackages_AreTheTrainPackagesOnTheOldPatch_AndTheEfTool_NeverAThirdPartyPackage()
    {
        var packages = DependencyBumper.ServicingPackages(AspnetBump(), Repository());

        Assert.Equal(["dotnet-ef", "Microsoft.AspNetCore.OpenApi", "Microsoft.EntityFrameworkCore.Design", "Microsoft.Extensions.Http.Resilience"], packages);
        Assert.Equal("11.0.1", DependencyBumper.ServicingTarget(AspnetBump()));
    }

    [Fact]
    public void AnAspnetPatchBump_MovesThePublishedTrainPackages_TheRuntimeProperty_AndTheEfTool_InTheSameEditSet()
    {
        var result = DependencyBumper.Plan(AspnetBump(), Repository(),
            Feed(["Microsoft.AspNetCore.OpenApi", "Microsoft.EntityFrameworkCore.Design", "dotnet-ef"]));

        Assert.Equal(DependencyBumpOutcome.NeedsPackageManager, result.Outcome);
        Assert.Equal(
            [".config/dotnet-tools.json", "Directory.Build.props", "Directory.Packages.props", "deploy/Dockerfile.back"],
            result.Edits.Select(edit => edit.Path));
        Assert.Equal(
            CentralPackages
                .Replace("\"Microsoft.AspNetCore.OpenApi\" Version=\"11.0.0\"", "\"Microsoft.AspNetCore.OpenApi\" Version=\"11.0.1\"", StringComparison.Ordinal)
                .Replace("\"Microsoft.EntityFrameworkCore.Design\" Version=\"11.0.0\"", "\"Microsoft.EntityFrameworkCore.Design\" Version=\"11.0.1\"", StringComparison.Ordinal),
            EditOf(result, "Directory.Packages.props"));
        Assert.Equal(BuildProps.Replace("<AetheusRuntimeImageVersion>11.0.0<", "<AetheusRuntimeImageVersion>11.0.1<", StringComparison.Ordinal),
            EditOf(result, "Directory.Build.props"));
        Assert.Equal(Dockerfile.Replace("11.0.0", "11.0.1", StringComparison.Ordinal), EditOf(result, "deploy/Dockerfile.back"));
        Assert.Equal(ToolManifest.Replace("11.0.0", "11.0.1", StringComparison.Ordinal), EditOf(result, ".config/dotnet-tools.json"));
        Assert.Equal([2, 3], result.Edits.Single(edit => edit.Path == "deploy/Dockerfile.back").Changes.Select(change => change.Line).Order());

        var lockRefresh = Assert.Single(result.LockRefreshes);
        Assert.Equal(("src/App/packages.lock.json", "src/App", "dotnet restore --force-evaluate"), (lockRefresh.LockFile, lockRefresh.WorkingDirectory, lockRefresh.Command));
        Assert.Contains("no 11.0.1 published on nuget.org: Microsoft.Extensions.Http.Resilience.", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void AThirdPartyPackage_AndAnUnpublishedTrainPackage_StayOnTheOldPatch()
    {
        var result = DependencyBumper.Plan(AspnetBump(), Repository(), Feed(["Microsoft.AspNetCore.OpenApi"], ["Microsoft.EntityFrameworkCore.Design"]));

        var central = EditOf(result, "Directory.Packages.props");
        Assert.Contains("\"Npgsql.EntityFrameworkCore.PostgreSQL\" Version=\"11.0.0\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Microsoft.Extensions.Http.Resilience\" Version=\"11.0.0\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Microsoft.EntityFrameworkCore.Design\" Version=\"11.0.0\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Microsoft.Extensions.Hosting\" Version=\"10.0.5\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Microsoft.AspNetCore.OpenApi\" Version=\"11.0.1\"", central, StringComparison.Ordinal);
        // dotnet-ef is not published at the target in this feed: neither the manifest nor the install line moves.
        Assert.DoesNotContain(result.Edits, edit => edit.Path == ".config/dotnet-tools.json");
        Assert.Equal(Dockerfile.Replace("aspnet:11.0.0", "aspnet:11.0.1", StringComparison.Ordinal), EditOf(result, "deploy/Dockerfile.back"));
        Assert.Contains("no 11.0.1 published on nuget.org: dotnet-ef, Microsoft.Extensions.Http.Resilience.", result.Reason, StringComparison.Ordinal);
        Assert.Contains("nuget.org did not answer: Microsoft.EntityFrameworkCore.Design.", result.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain("Npgsql", result.Reason, StringComparison.Ordinal);
    }

    /// <summary>Decision of 2026-12-09: the update's "Left behind" note gets only what did not move. A full alignment leaves nothing behind,
    /// even though its reason lists what moved; a partial one names only the packages that stayed on the old patch.</summary>
    [Fact]
    public void AFullAlignment_LeavesNothingBehind_EvenThoughItsReasonSaysWhatMoved()
    {
        var result = DependencyBumper.Plan(AspnetBump(), Repository(),
            Feed(["Microsoft.AspNetCore.OpenApi", "Microsoft.EntityFrameworkCore.Design", "Microsoft.Extensions.Http.Resilience", "dotnet-ef"]));

        Assert.Contains("moved with the image: dotnet-ef, Microsoft.AspNetCore.OpenApi", result.Reason, StringComparison.Ordinal);
        Assert.Null(result.LeftBehind);
    }

    [Fact]
    public void APartialAlignment_LeavesBehindOnlyThePackagesThatDidNotMove()
    {
        var result = DependencyBumper.Plan(AspnetBump(), Repository(), Feed(["Microsoft.AspNetCore.OpenApi"], ["Microsoft.EntityFrameworkCore.Design"]));

        Assert.Contains("no 11.0.1 published on nuget.org: dotnet-ef, Microsoft.Extensions.Http.Resilience.", result.LeftBehind, StringComparison.Ordinal);
        Assert.Contains("nuget.org did not answer: Microsoft.EntityFrameworkCore.Design.", result.LeftBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("moved with the image", result.LeftBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("runtime properties moved", result.LeftBehind, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore.OpenApi", result.LeftBehind, StringComparison.Ordinal);
    }

    /// <summary>Without a registry answer no package moves (a version is never written unchecked); the runtime property, which the image itself
    /// proves, still moves with the image, so the delivery check that compares them does not refuse the bump commit.</summary>
    [Fact]
    public void WithoutARegistryAnswer_NoPackageMoves_ButTheRuntimePropertyFollowsTheImage()
    {
        var result = DependencyBumper.Plan(AspnetBump(), Repository());

        Assert.Equal(["Directory.Build.props", "deploy/Dockerfile.back"], result.Edits.Select(edit => edit.Path));
        Assert.Contains("<AetheusRuntimeImageVersion>11.0.1</AetheusRuntimeImageVersion>", EditOf(result, "Directory.Build.props"), StringComparison.Ordinal);
        Assert.Contains("<AetheusLinkerPackVersion>11.0.0</AetheusLinkerPackVersion>", EditOf(result, "Directory.Build.props"), StringComparison.Ordinal);
        Assert.Contains("--version 11.0.0", EditOf(result, "deploy/Dockerfile.back"), StringComparison.Ordinal);
        Assert.Contains("not checked on nuget.org: dotnet-ef, Microsoft.AspNetCore.OpenApi", result.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Aspnet, "11.0.0", "12.0.0")]
    [InlineData(Aspnet, "10.0.7", "11.0.1")]
    [InlineData("node", "11.0.0", "11.0.1")]
    public void AnImageThatIsNotADotnetPatchBump_MovesOnlyItsFromLines(string image, string from, string to)
    {
        var files = Repository();
        files["deploy/Dockerfile.back"] = $"FROM {image}:{from}\n";

        var result = DependencyBumper.Plan(new DependencyBumpRequest("docker", image, from, to, "deploy/Dockerfile.back"), files, Feed(["Microsoft.AspNetCore.OpenApi"]));

        Assert.Equal(DependencyBumpOutcome.Complete, result.Outcome);
        Assert.Equal($"FROM {image}:{to}\n", Assert.Single(result.Edits).Content);
        Assert.Null(result.Reason);
        Assert.Empty(DependencyBumper.ServicingPackages(new DependencyBumpRequest("docker", image, from, to, "deploy/Dockerfile.back"), files));
    }

    [Fact]
    public void AnSdkImageBump_MovesTheGlobalJsonSdkVersionItNames_AndNoPackage()
    {
        const string GlobalJson = "{\n  \"sdk\": {\n    \"version\": \"11.0.100\",\n    \"rollForward\": \"latestPatch\"\n  }\n}\n";
        var files = Repository();
        files["global.json"] = GlobalJson;
        var request = new DependencyBumpRequest("docker", "mcr.microsoft.com/dotnet/sdk", "11.0.100", "11.0.101", "deploy/Dockerfile.back");

        var result = DependencyBumper.Plan(request, files, Feed(["Microsoft.AspNetCore.OpenApi"]));

        Assert.Equal(["deploy/Dockerfile.back", "global.json"], result.Edits.Select(edit => edit.Path));
        Assert.Equal(GlobalJson.Replace("11.0.100", "11.0.101", StringComparison.Ordinal), EditOf(result, "global.json"));
        Assert.Empty(DependencyBumper.ServicingPackages(request, files));
    }

    /// <summary>The path of a real plan: the tree read from the repository, the registry asked for each package of the train, the answer
    /// turned into the alignment. Npgsql is never asked for.</summary>
    [Fact]
    public async Task ARemediationPlan_AsksTheRegistryForEachTrainPackage_AndMovesOnlyThosePublishedAtThePatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = Repository();
        var source = Substitute.For<IProjectSourceReader>();
        source.ReadTreeAsync(1, "main", Arg.Any<CancellationToken>())
            .Returns(new ProjectSourceTree("abc", [.. files.Keys.Select(path => new ProjectSourceFile(path, "blob"))]));
        source.OpenFileAsync(1, "abc", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new MemoryStream(Encoding.UTF8.GetBytes(files[call.ArgAt<string>(2)])));
        var resolver = Substitute.For<IPackageVersionResolver>();
        resolver.ListVersionsAsync(PackageFeedType.NuGet, string.Empty, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<string>(2) switch
            {
                "Microsoft.Extensions.Http.Resilience" => Listed("10.4.0", "11.0.0"),
                "Microsoft.EntityFrameworkCore.Design" => new PackageVersionListResult(PackageResolveOutcome.Error, []),
                _ => Listed("11.0.0", "11.0.1", "11.0.2-preview.1")
            });
        var git = new CveRemediationGit(
            source, Substitute.For<IGitLightService>(), Substitute.For<IGitLightCliService>(), Substitute.For<IGitLightRepository>(),
            Substitute.For<IGitSmartHttpService>(), new CveRemediationRepository(null!), new CveWatchRegistryVersions(resolver, _cache));

        var plan = await git.PlanAsync(1, "main", AspnetBump(), ct);

        Assert.Null(plan.Failure);
        var central = plan.Result!.Edits.Single(edit => edit.Path == "Directory.Packages.props").Content;
        Assert.Contains("\"Microsoft.AspNetCore.OpenApi\" Version=\"11.0.1\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Microsoft.EntityFrameworkCore.Design\" Version=\"11.0.0\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Microsoft.Extensions.Http.Resilience\" Version=\"11.0.0\"", central, StringComparison.Ordinal);
        Assert.Contains("\"Npgsql.EntityFrameworkCore.PostgreSQL\" Version=\"11.0.0\"", central, StringComparison.Ordinal);
        Assert.Contains(plan.Result.Edits, edit => edit.Path == ".config/dotnet-tools.json");
        await resolver.DidNotReceive().ListVersionsAsync(Arg.Any<PackageFeedType>(), Arg.Any<string>(), "Npgsql.EntityFrameworkCore.PostgreSQL", Arg.Any<CancellationToken>());
        await resolver.Received(4).ListVersionsAsync(PackageFeedType.NuGet, string.Empty, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private static PackageVersionListResult Listed(params string[] versions) =>
        new(PackageResolveOutcome.Resolved, [.. versions.Select(version => new PublishedPackageVersion(version, null))]);
}
