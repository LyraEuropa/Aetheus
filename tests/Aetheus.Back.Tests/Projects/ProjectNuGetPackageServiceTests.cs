// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Text;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.PackageFeeds;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Projects;

/// <summary>VER-27: the version of a library project is the latest stable one nuget.org publishes. The real resolver reads a
/// scripted nuget.org (only the HTTP transport is a double); what it cannot read is never turned into a version.</summary>
public sealed class ProjectNuGetPackageServiceTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);

    private readonly FakeNuGet _nuget = new();
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
    private readonly Project _project = new() { Id = 52, Name = "LE-Documents", OrganizationId = 1 };
    private readonly ProjectNuGetPackageService _sut;

    public ProjectNuGetPackageServiceTests()
    {
        _db.Projects.Add(_project);
        _db.SaveChanges();
        var clock = new FixedClock(Now);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(_nuget, disposeHandler: false));
        _sut = new ProjectNuGetPackageService(new ProjectNuGetPackageRepository(_db),
            new PackageVersionResolver(factory, NullLogger<PackageVersionResolver>.Instance, clock),
            Substitute.For<IAuditService>(), Substitute.For<IEntityChangeNotifier>(), clock);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALibraryOnNuGet_TakesTheLatestStableVersionPublishedThere()
    {
        _nuget.Answer(HttpStatusCode.OK, """{"versions":["1.0.0","1.1.0","1.2.0-preview.1"]}""");

        Assert.True(await _sut.SetPackageAsync(52, "  LyraEuropa.Documents ", Ct));

        Assert.Equal("LyraEuropa.Documents", _project.NuGetPackageId);
        Assert.Equal("1.1.0", _project.NuGetVersion);
        Assert.Equal(NuGetVersionState.Published, _project.NuGetVersionState);
        Assert.Equal(Now, _project.NuGetVersionCheckedAt);
        Assert.Equal(
            ["https://api.nuget.org/v3-flatcontainer/lyraeuropa.documents/index.json",
                "https://api.nuget.org/v3/registration5-gz-semver2/lyraeuropa.documents/1.1.0.json"],
            _nuget.Requests);
    }

    [Fact]
    public async Task AVersionWithdrawnFromNuGet_IsPassedOver()
    {
        _nuget.Answer(HttpStatusCode.OK, """{"versions":["1.0.0","1.1.0"]}""");
        _nuget.Withdrawn.Add("1.1.0");

        await _sut.SetPackageAsync(52, "LyraEuropa.Documents", Ct);

        Assert.Equal("1.0.0", _project.NuGetVersion);
        Assert.Equal(NuGetVersionState.Published, _project.NuGetVersionState);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "")]
    [InlineData(HttpStatusCode.OK, """{"versions":[]}""")]
    [InlineData(HttpStatusCode.OK, """{"versions":["1.0.0-rc.1"]}""")]
    public async Task APackageWithoutAStableVersionOnNuGet_HasNoVersion(HttpStatusCode status, string body)
    {
        _nuget.Answer(status, body);

        await _sut.SetPackageAsync(52, "LyraEuropa.Mcp", Ct);

        Assert.Null(_project.NuGetVersion);
        Assert.Equal(NuGetVersionState.NotPublished, _project.NuGetVersionState);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(null)]
    public async Task NuGetUnavailable_BeforeAnyReading_LeavesTheVersionUnknown(HttpStatusCode? status)
    {
        _nuget.Answer(status, "");

        await _sut.SetPackageAsync(52, "LyraEuropa.Documents", Ct);

        Assert.Null(_project.NuGetVersion);
        Assert.Null(_project.NuGetVersionCheckedAt);
        Assert.Equal(NuGetVersionState.Unreachable, _project.NuGetVersionState);
    }

    [Fact]
    public async Task NuGetUnavailable_LaterOn_KeepsTheVersionReadBeforeWithItsDate()
    {
        var readBefore = Now.AddDays(-1);
        _project.NuGetPackageId = "LyraEuropa.Documents";
        _project.NuGetVersion = "1.1.0";
        _project.NuGetVersionCheckedAt = readBefore;
        _project.NuGetVersionState = NuGetVersionState.Published;
        await _db.SaveChangesAsync(Ct);
        _nuget.Answer(null, "");

        await _sut.RefreshAllAsync(Ct);

        Assert.Equal("1.1.0", _project.NuGetVersion);
        Assert.Equal(readBefore, _project.NuGetVersionCheckedAt);
        Assert.Equal(NuGetVersionState.Unreachable, _project.NuGetVersionState);
    }

    [Fact]
    public async Task NoVersionHasARegistrationLeaf_KeepsTheVersionReadBeforeWithItsDate()
    {
        var readBefore = Now.AddDays(-1);
        _project.NuGetPackageId = "LyraEuropa.Documents";
        _project.NuGetVersion = "1.0.0";
        _project.NuGetVersionCheckedAt = readBefore;
        _project.NuGetVersionState = NuGetVersionState.Published;
        await _db.SaveChangesAsync(Ct);
        _nuget.Answer(HttpStatusCode.OK, """{"versions":["1.0.0","1.1.0"]}""");
        _nuget.WithoutLeaf.UnionWith(["1.0.0", "1.1.0"]);

        await _sut.RefreshAllAsync(Ct);

        Assert.Equal("1.0.0", _project.NuGetVersion);
        Assert.Equal(readBefore, _project.NuGetVersionCheckedAt);
        Assert.Equal(NuGetVersionState.Unreachable, _project.NuGetVersionState);
    }

    [Fact]
    public async Task ClearingThePackage_ForgetsItsVersionAndAsksNuGetNothing()
    {
        _project.NuGetPackageId = "LyraEuropa.Documents";
        _project.NuGetVersion = "1.1.0";
        _project.NuGetVersionState = NuGetVersionState.Published;
        await _db.SaveChangesAsync(Ct);

        await _sut.SetPackageAsync(52, " ", Ct);

        Assert.Null(_project.NuGetPackageId);
        Assert.Null(_project.NuGetVersion);
        Assert.Equal(NuGetVersionState.NotChecked, _project.NuGetVersionState);
        Assert.Empty(_nuget.Requests);
    }

    [Fact]
    public async Task AnUnknownProject_IsNotFound() => Assert.False(await _sut.SetPackageAsync(999, "LyraEuropa.Mail", Ct));

    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    /// <summary>nuget.org: one scripted answer of its flat container (a null status is a connection that fails), and a
    /// registration leaf that says whether a version is listed.</summary>
    private sealed class FakeNuGet : HttpMessageHandler
    {
        private HttpStatusCode? _status;
        private string _body = string.Empty;

        public List<string> Requests { get; } = [];
        public HashSet<string> Withdrawn { get; } = [];
        public HashSet<string> WithoutLeaf { get; } = [];

        public void Answer(HttpStatusCode? status, string body) => (_status, _body) = (status, body);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            if (request.RequestUri.AbsolutePath.StartsWith("/v3/registration5", StringComparison.Ordinal))
            {
                var version = Path.GetFileNameWithoutExtension(request.RequestUri.AbsolutePath);
                if (WithoutLeaf.Contains(version))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                var listed = !Withdrawn.Contains(version);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(listed ? """{"listed":true}""" : """{"listed":false}""", Encoding.UTF8, "application/json")
                });
            }

            return _status is { } status
                ? Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(_body, Encoding.UTF8, "application/json") })
                : throw new HttpRequestException("nuget.org is unreachable");
        }
    }
}
