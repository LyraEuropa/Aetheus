// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;
using System.Net;
using System.Text;
using Aetheus.Back.Components.PackageFeeds;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.PackageFeeds;

/// <summary>VER-28: the latest stable version nuget.org lists. The real resolver reads a scripted nuget.org (only the HTTP
/// transport is a double), whose registration leaves are gzip-compressed as the real ones are.</summary>
public sealed class NuGetListedVersionTests
{
    private const string Leaves = "https://api.nuget.org/v3/registration5-gz-semver2/some.package/";

    private readonly FakeTimeProvider _clock = new();
    private readonly FakeNuGet _nuget;
    private readonly PackageVersionResolver _sut;

    public NuGetListedVersionTests()
    {
        _nuget = new FakeNuGet(_clock);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient("package-feeds").Returns(_ => new HttpClient(_nuget, disposeHandler: false));
        _sut = new PackageVersionResolver(factory, NullLogger<PackageVersionResolver>.Instance, _clock);
    }

    private Task<PackageResolveResult> ResolveAsync() =>
        _sut.ResolveLatestListedNuGetAsync("Some.Package", TestContext.Current.CancellationToken);

    [Fact]
    public async Task TheNewestStableVersionIsListed_OneLeafIsRead()
    {
        _nuget.Versions = ["1.0.0", "1.1.0", "2.0.0-rc.1"];
        _nuget.Leaf("1.1.0", """{"listed":true}""");

        Assert.Equal(new PackageResolveResult(PackageResolveOutcome.Resolved, "1.1.0", null), await ResolveAsync());
        Assert.Equal([$"{Leaves}1.1.0.json"], _nuget.LeafRequests);
    }

    [Fact]
    public async Task WithdrawnVersions_ArePassedOver()
    {
        _nuget.Versions = ["1.0.0", "1.1.0", "1.2.0"];
        _nuget.Leaf("1.2.0", """{"listed":false}""");
        _nuget.Leaf("1.1.0", """{"packageContent":"documented default: no flag is a listed version"}""");

        Assert.Equal("1.1.0", (await ResolveAsync()).LatestVersion);
        Assert.Equal([$"{Leaves}1.2.0.json", $"{Leaves}1.1.0.json"], _nuget.LeafRequests);
    }

    [Fact]
    public async Task EveryVersionWithdrawn_IsNotFound()
    {
        _nuget.Versions = ["1.0.0", "1.1.0"];
        _nuget.Leaf("1.0.0", """{"listed":false}""");
        _nuget.Leaf("1.1.0", """{"listed":false}""");

        Assert.Equal(PackageResolveOutcome.NotFound, (await ResolveAsync()).Outcome);
    }

    [Fact]
    public async Task NoVersionHasALeaf_GivesNoAnswer_NotAnUnpublishedPackage()
    {
        _nuget.Versions = ["1.0.0", "1.1.0"];

        Assert.Equal(new PackageResolveResult(PackageResolveOutcome.Error, null, null), await ResolveAsync());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task AVersionWithoutALeaf_IsUnknown_AndNoOlderOneIsGivenAsTheLatest(string olderListed)
    {
        _nuget.Versions = ["1.0.0", "1.1.0", "1.2.0"];
        _nuget.Leaf("1.2.0", """{"listed":false}""");
        _nuget.Leaf("1.0.0", $$"""{"listed":{{olderListed}}}""");

        Assert.Equal(new PackageResolveResult(PackageResolveOutcome.Error, null, null), await ResolveAsync());
        Assert.Equal([$"{Leaves}1.2.0.json", $"{Leaves}1.1.0.json"], _nuget.LeafRequests);
    }

    /// <summary>No single request reaches its own limit; the clock is a double, moved by each request, so nothing waits.</summary>
    [Fact]
    public async Task TheWholeReading_StopsAtItsTimeLimit()
    {
        _nuget.Versions = ["1.0.0", "1.1.0", "1.2.0", "1.3.0", "1.4.0"];
        _nuget.Leaf("1.0.0", """{"listed":true}""");
        foreach (var version in _nuget.Versions[1..]) _nuget.Leaf(version, """{"listed":false}""");
        _nuget.TimeTaken = TimeSpan.FromSeconds(10);

        Assert.Equal(new PackageResolveResult(PackageResolveOutcome.Error, null, null), await ResolveAsync());
        // The list, one leaf, then the leaf during which the 30 seconds end.
        Assert.Equal(2, _nuget.LeafRequests.Count);
    }

    [Fact]
    public async Task TooManyWithdrawnVersions_StopsWithoutAnAnswer()
    {
        _nuget.Versions = [.. Enumerable.Range(0, NuGetListedVersionReader.MaxVersionsChecked + 1).Select(i => $"1.{i}.0")];
        foreach (var version in _nuget.Versions) _nuget.Leaf(version, """{"listed":false}""");

        Assert.Equal(PackageResolveOutcome.Error, (await ResolveAsync()).Outcome);
        Assert.Equal(NuGetListedVersionReader.MaxVersionsChecked, _nuget.LeafRequests.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, "", PackageResolveOutcome.RateLimited)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "", PackageResolveOutcome.Error)]
    [InlineData(HttpStatusCode.OK, "not json", PackageResolveOutcome.Error)]
    [InlineData(HttpStatusCode.OK, "[]", PackageResolveOutcome.Error)]
    public async Task AnUnusableLeaf_GivesNoVersion(HttpStatusCode status, string body, PackageResolveOutcome expected)
    {
        _nuget.Versions = ["1.0.0", "1.1.0"];
        _nuget.Leaf("1.0.0", """{"listed":true}""");
        _nuget.Leaf("1.1.0", body, status);

        var result = await ResolveAsync();

        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.LatestVersion);
    }

    [Fact]
    public async Task ALeafTooLargeOnceDecompressed_GivesNoVersion()
    {
        _nuget.Versions = ["1.1.0"];
        _nuget.Leaf("1.1.0", $$"""{"listed":true,"padding":"{{new string(' ', 128 * 1024)}}"}""");

        Assert.Equal(PackageResolveOutcome.Error, (await ResolveAsync()).Outcome);
    }

    [Fact]
    public async Task TheOtherReadings_AskForNoLeaf()
    {
        _nuget.Versions = ["1.0.0", "1.1.0"];
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("1.1.0", (await _sut.ResolveLatestAsync(PackageFeedType.NuGet, "", "Some.Package", ct)).LatestVersion);
        Assert.Equal(2, (await _sut.ListVersionsAsync(PackageFeedType.NuGet, "", "Some.Package", ct)).Versions.Count);
        Assert.Empty(_nuget.LeafRequests);
    }

    private sealed class FakeNuGet(FakeTimeProvider clock) : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _leaves = [];

        public string[] Versions { get; set; } = [];
        public List<string> LeafRequests { get; } = [];
        public TimeSpan TimeTaken { get; set; }

        public void Leaf(string version, string body, HttpStatusCode status = HttpStatusCode.OK) =>
            _leaves[$"{Leaves}{version}.json"] = (status, body);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url != "https://api.nuget.org/v3-flatcontainer/some.package/index.json")
                LeafRequests.Add(url);
            clock.Advance(TimeTaken);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<HttpResponseMessage>(cancellationToken);
            if (!url.StartsWith(Leaves, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"versions":[{{string.Join(',', Versions.Select(version => $"\"{version}\""))}}]}""")
                });

            return Task.FromResult(_leaves.TryGetValue(url, out var leaf)
                ? new HttpResponseMessage(leaf.Status) { Content = new ByteArrayContent(Compress(leaf.Body)) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static byte[] Compress(string body)
        {
            using var result = new MemoryStream();
            using (var gzip = new GZipStream(result, CompressionLevel.Fastest))
                gzip.Write(Encoding.UTF8.GetBytes(body));
            return result.ToArray();
        }
    }
}
