// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.Shared;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static Aetheus.Back.IntegrationTests.BugReportTestSupport;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// POST /api/bug-reports (docs/contracts/bug-report-api.md) against the real pipeline and a real PostgreSQL:
/// the five answers of the contract, the hashed and revocable keys, the idempotent retry, the isolation of
/// projects and the per-key limit. The inbox side (who may read it) is in <see cref="BugReportInboxHttpIntegrationTests"/>.
/// </summary>
public sealed class BugReportIngestionHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task ValidReport_Is201_ThenTheSameReportIdIs200WithTheSameId_AndStoresOneRowAndOneFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "a");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var anonymous = factory.CreateClient();
        var reportId = Guid.NewGuid();

        var first = await anonymous.SendAsync(Request(key, ReportJson(reportId), Png), ct);
        Assert.True(first.StatusCode == HttpStatusCode.Created, await first.Content.ReadAsStringAsync(ct));
        var id = await ReadIdAsync(first);

        var retry = await anonymous.SendAsync(Request(key, ReportJson(reportId), Png), ct);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(id, await ReadIdAsync(retry));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.BugReports.AsNoTracking().Where(report => report.ProjectId == project.ProjectId).ToListAsync(ct);
        var row = Assert.Single(rows);
        Assert.Equal(id, row.Id);
        Assert.Equal(reportId, row.ReportId);
        Assert.Equal("storefront", row.AppName);
        Assert.Equal("Alice Martin", row.UserName);
        Assert.Equal(BugReportStatus.Open, row.Status);
        Assert.Equal(new DateTime(2026, 12, 18, 10, 15, 30, DateTimeKind.Utc), row.ReportedAt);
        Assert.NotNull(row.ScreenshotPath);
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var file = Path.Combine(configuration["ArtifactStorage:BasePath"]!, row.ScreenshotPath);
        Assert.Equal(Png, await File.ReadAllBytesAsync(file, ct));
    }

    [Fact]
    public async Task ReportWithoutScreenshot_Is201_AndStoresNoFile()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "n");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var client = factory.CreateClient();

        var response = await client.SendAsync(Request(key, ReportJson(Guid.NewGuid())), ct);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().BugReports.AsNoTracking()
            .SingleAsync(report => report.ProjectId == project.ProjectId, ct);
        Assert.Null(row.ScreenshotPath);
    }

    [Fact]
    public async Task TwoConcurrentSendsOfOneReport_StoreExactlyOneRow()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "r");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var client = factory.CreateClient();
        var reportId = Guid.NewGuid();

        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => client.SendAsync(Request(key, ReportJson(reportId), Png), ct)));

        Assert.All(responses, response => Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK }));
        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        var ids = await Task.WhenAll(responses.Select(ReadIdAsync));
        Assert.Single(ids.Distinct());
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.BugReports.CountAsync(report => report.ProjectId == project.ProjectId, ct));
        // The racing sends that lost removed their screenshot: one file stays.
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var folder = Path.Combine(configuration["ArtifactStorage:BasePath"]!, "bug-reports", project.ProjectId.ToString());
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task UnknownMissingMalformedAndRevokedKeys_Are401_AndNothingIsStored()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "k");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (keyId, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Request(key, ReportJson(Guid.NewGuid())), ct)).StatusCode);

        foreach (var bad in new string?[] { null, "", "aeth_bug_" + new string('x', 43) + "=", "not-a-key", key + "x", key.ToUpperInvariant() })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request(bad, ReportJson(Guid.NewGuid())), ct)).StatusCode);

        var revoke = await admin.PostAsync($"/api/projects/{project.ProjectId}/bug-report-keys/{keyId}/revoke", null, ct);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Request(key, ReportJson(Guid.NewGuid())), ct)).StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.BugReports.CountAsync(report => report.ProjectId == project.ProjectId, ct));
    }

    [Fact]
    public async Task Key_IsStoredOnlyAsAKeyedHash_AndListedByPrefixOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "h");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (keyId, key) = await CreateKeyAsync(admin, project.ProjectId, "billing");

        using (var scope = factory.Services.CreateScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<AppDbContext>().BugReportKeys.AsNoTracking()
                .SingleAsync(item => item.Id == keyId, ct);
            Assert.DoesNotContain(key, new[] { row.KeyHash, row.KeyPrefix, row.Name }, StringComparer.Ordinal);
            Assert.Equal(scope.ServiceProvider.GetRequiredService<TokenHashKeys>().Hash(TokenHashPurpose.BugReportKey, key), row.KeyHash);
            Assert.StartsWith(row.KeyPrefix, key, StringComparison.Ordinal);
            Assert.True(row.KeyPrefix.Length < key.Length / 2);
        }

        var list = await admin.GetAsync($"/api/projects/{project.ProjectId}/bug-report-keys", ct);
        var body = await list.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Contains("billing", body, StringComparison.Ordinal);
        Assert.DoesNotContain(key, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OversizedBodiesAndStates_Are413()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "l");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var client = factory.CreateClient();

        // The whole body over 10 MiB: refused from its declared length.
        var tooBig = (byte[])Png.Clone();
        Array.Resize(ref tooBig, BugReportLimits.MaxRequestBytes + 1);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(Request(key, ReportJson(Guid.NewGuid()), tooBig), ct)).StatusCode);

        // The report part over 1 MiB (the body itself is under 10 MiB).
        var bigDescription = new string('d', BugReportLimits.MaxReportJsonBytes);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(Request(key, ReportJson(Guid.NewGuid(), bigDescription)), ct)).StatusCode);

        // One state over 256 KiB.
        var bigState = new { blob = new string('s', BugReportLimits.MaxStateBytes) };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(Request(key, ReportJson(Guid.NewGuid(), jsState: bigState)), ct)).StatusCode);

        using var scope = factory.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AppDbContext>().BugReports
            .CountAsync(report => report.ProjectId == project.ProjectId, ct));
    }

    [Fact]
    public async Task ChunkedBodyOverTheLimit_Is413_WithoutADeclaredLength()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "c");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var client = factory.CreateClient();
        var tooBig = (byte[])Png.Clone();
        Array.Resize(ref tooBig, BugReportLimits.MaxRequestBytes + 4096);

        var request = Request(key, ReportJson(Guid.NewGuid()), tooBig);
        // Hide the length: the multipart content is streamed, so the server must stop it while reading.
        request.Content = new UnknownLengthContent(request.Content!);
        var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task MalformedRequests_Are400()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var project = await SeedProjectAsync(factory, "m");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, key) = await CreateKeyAsync(admin, project.ProjectId);
        using var client = factory.CreateClient();
        var ok = ReportJson(Guid.NewGuid());

        var deep = Enumerable.Range(0, 40).Aggregate((object)"leaf", (inner, _) => new { n = inner });
        var cases = new Dictionary<string, HttpRequestMessage>
        {
            ["no report part"] = Request(key, null, Png),
            ["json that is not json"] = Request(key, "{not json"),
            ["empty report id"] = Request(key, ReportJson(Guid.Empty)),
            ["empty description"] = Request(key, ReportJson(Guid.NewGuid(), "   ")),
            ["nul in description"] = Request(key, ReportJson(Guid.NewGuid(), "bad\u0000text")),
            ["state is not an object"] = Request(key, ReportJson(Guid.NewGuid(), jsState: "text")),
            ["state too deep"] = Request(key, ReportJson(Guid.NewGuid(), jsState: deep)),
            ["screenshot is not a png"] = Request(key, ok, "GIF89a...."u8.ToArray()),
            ["screenshot of the wrong type"] = Request(key, ok, Png, "image/jpeg"),
            ["screenshot too many pixels"] = Request(key, ok, PngWithSize(9000, 9000)),
            ["screenshot side too long"] = Request(key, ok, PngWithSize(20000, 10)),
            ["screenshot truncated"] = Request(key, ok, Png[..40]),
            ["unexpected part"] = RequestWithExtraPart(key, ok),
            ["not multipart"] = new HttpRequestMessage(HttpMethod.Post, "/api/bug-reports")
            {
                Content = JsonContent.Create(new { reportId = Guid.NewGuid() }),
                Headers = { { "X-Bug-Report-Key", key } }
            }
        };

        foreach (var (name, request) in cases)
        {
            var response = await client.SendAsync(request, ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{name}: {(int)response.StatusCode}");
            // A refusal names the problem, never echoes the key it was sent with.
            Assert.DoesNotContain(key, await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        }

        using var scope = factory.Services.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AppDbContext>().BugReports
            .CountAsync(report => report.ProjectId == project.ProjectId, ct));
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var folder = Path.Combine(configuration["ArtifactStorage:BasePath"]!, "bug-reports", project.ProjectId.ToString());
        Assert.False(Directory.Exists(folder) && Directory.GetFiles(folder).Length > 0, "A refused report left a file behind.");
    }

    [Fact]
    public async Task AKeyOfProjectA_NeverWritesIntoB_AndTheSameReportIdIsIndependentPerProject()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var a = await SeedProjectAsync(factory, "pa");
        var b = await SeedProjectAsync(factory, "pb");
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        var (_, keyA) = await CreateKeyAsync(admin, a.ProjectId);
        var (_, keyB) = await CreateKeyAsync(admin, b.ProjectId);
        using var client = factory.CreateClient();
        var shared = Guid.NewGuid();

        var fromA = await client.SendAsync(Request(keyA, ReportJson(shared), Png), ct);
        var fromB = await client.SendAsync(Request(keyB, ReportJson(shared), Png), ct);
        // Same sender identifier, two projects: two reports, never a 200 "already received" across projects.
        Assert.Equal(HttpStatusCode.Created, fromA.StatusCode);
        Assert.Equal(HttpStatusCode.Created, fromB.StatusCode);
        Assert.NotEqual(await ReadIdAsync(fromA), await ReadIdAsync(fromB));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.BugReports.CountAsync(report => report.ProjectId == a.ProjectId, ct));
        Assert.Equal(1, await db.BugReports.CountAsync(report => report.ProjectId == b.ProjectId, ct));
        // A key of A does not exist for B's key list either.
        var listB = await admin.GetFromJsonAsync<List<BugReportKeyDto>>(
            $"/api/projects/{b.ProjectId}/bug-report-keys", IntegrationJsonOptions.Default, ct);
        Assert.Single(listB!);
    }

    [Fact]
    public async Task EachKeyHasItsOwnRateLimit_AndAnExhaustedKeyIs429WithoutAffectingAnother()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var baseFactory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var factory = baseFactory.WithWebHostBuilder(builder => builder.UseSetting("BugReports:PermitsPerKeyPerMinute", "2"));
        var a = await SeedProjectAsync(baseFactory, "ra");
        var b = await SeedProjectAsync(baseFactory, "rb");
        using var admin = await IntegrationUsers.AdminClientAsync(baseFactory);
        var (_, keyA) = await CreateKeyAsync(admin, a.ProjectId);
        var (_, keyB) = await CreateKeyAsync(admin, b.ProjectId);
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Request(keyA, ReportJson(Guid.NewGuid())), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Request(keyA, ReportJson(Guid.NewGuid())), ct)).StatusCode);
        var limited = await client.SendAsync(Request(keyA, ReportJson(Guid.NewGuid())), ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter is not null);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Request(keyB, ReportJson(Guid.NewGuid())), ct)).StatusCode);
    }

    private static HttpRequestMessage RequestWithExtraPart(string key, string reportJson)
    {
        var request = Request(key, reportJson);
        ((MultipartFormDataContent)request.Content!).Add(new StringContent("x"), "other");
        return request;
    }

    /// <summary>Wraps a content so the request carries no Content-Length (chunked transfer).</summary>
    private sealed class UnknownLengthContent : HttpContent
    {
        private readonly HttpContent _inner;

        public UnknownLengthContent(HttpContent inner)
        {
            _inner = inner;
            foreach (var header in inner.Headers)
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            Headers.ContentLength = null;
        }

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            _inner.CopyToAsync(stream, context);

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }
}
