// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.PackageFeeds;
using Aetheus.Back.Components.Projects;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aetheus.Back.IntegrationTests;

/// <summary>VER-27 over real HTTP and a real PostgreSQL (its migration included): a library's package is set once, nuget.org is
/// read then and by the worker, and the project pages only read what was stored. Only nuget.org is a double.</summary>
public sealed class ProjectNuGetPackageHttpIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ALibraryShowsTheStoredNuGetVersion_AndNoPageViewAsksNuGet()
    {
        var registry = new ScriptedRegistry();
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPackageVersionResolver>();
            services.AddSingleton<IPackageVersionResolver>(registry);
        }));
        var tenant = await RbacAuditSeed.SeedTenantAsync(host.Services, "nuget");
        await using (var seed = host.Services.CreateAsyncScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Releases.Add(new Release { ProjectId = tenant.ProjectId, Version = "1.0.1", Status = ReleaseStatus.Published, PublishedAt = DateTime.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var admin = await IntegrationUsers.AdminClientAsync(host);
        var path = $"/api/Projects/{tenant.ProjectId}/nuget-package";

        using var refused = await admin.PutAsJsonAsync(path, new SetProjectNuGetPackageRequest { PackageId = "not a package" }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(0, registry.Calls);

        registry.Latest = "1.1.0";
        using var set = await admin.PutAsJsonAsync(path, new SetProjectNuGetPackageRequest { PackageId = "LyraEuropa.Documents" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);

        for (var view = 0; view < 3; view++)
        {
            var detail = await admin.GetFromJsonAsync<ProjectDetailDto>($"/api/Projects/{tenant.ProjectId}", IntegrationJsonOptions.Default, Ct);
            Assert.Equal("1.1.0", detail!.NuGetPackage!.Version);
            Assert.Equal(NuGetVersionState.Published, detail.NuGetPackage.State);
            Assert.Equal("1.0.1", detail.CandidateVersion);
            var list = await admin.GetFromJsonAsync<PaginatedResult<ProjectDto>>("/api/Projects?page=1&pageSize=100", IntegrationJsonOptions.Default, Ct);
            Assert.Equal("1.1.0", list!.Items.Single(project => project.Id == tenant.ProjectId).NuGetPackage!.Version);
        }
        Assert.Equal(1, registry.Calls);

        // nuget.org stops answering: the next reading keeps the version and its date, and says so.
        registry.Latest = null;
        await using (var refresh = host.Services.CreateAsyncScope())
            await refresh.ServiceProvider.GetRequiredService<IProjectNuGetPackageService>().RefreshAllAsync(Ct);

        var stale = await admin.GetFromJsonAsync<ProjectDetailDto>($"/api/Projects/{tenant.ProjectId}", IntegrationJsonOptions.Default, Ct);
        Assert.Equal("1.1.0", stale!.NuGetPackage!.Version);
        Assert.Equal(NuGetVersionState.Unreachable, stale.NuGetPackage.State);
        Assert.NotNull(stale.NuGetPackage.CheckedAt);
    }

    /// <summary>VER-28: the package is changed by a request while nuget.org is being read for the former one. The change is made
    /// inside the reading itself, so the order is the same on every run and nothing waits. The former reading brings back
    /// <paramref name="late"/>, or fails when it is null: neither may touch what is known of the new package.</summary>
    [Theory]
    [InlineData("1.2.0", "3.0.0", NuGetVersionState.Published)]
    [InlineData("1.2.0", null, NuGetVersionState.Unreachable)]
    [InlineData(null, "3.0.0", NuGetVersionState.Published)]
    public async Task APackageChangedWhileNuGetIsRead_TakesNothingFromTheFormerReading(string? late, string? answered, NuGetVersionState state)
    {
        var registry = new ScriptedRegistry { Latest = "1.1.0" };
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPackageVersionResolver>();
            services.AddSingleton<IPackageVersionResolver>(registry);
        }));
        var tenant = await RbacAuditSeed.SeedTenantAsync(host.Services, "nuget-race");
        using var admin = await IntegrationUsers.AdminClientAsync(host);
        var path = $"/api/Projects/{tenant.ProjectId}/nuget-package";
        using var set = await admin.PutAsJsonAsync(path, new SetProjectNuGetPackageRequest { PackageId = "LyraEuropa.Documents" }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);

        // The answer about the former package comes back too late.
        registry.Latest = late;
        registry.DuringNextRead = async () =>
        {
            registry.Latest = answered;
            using var changed = await admin.PutAsJsonAsync(path, new SetProjectNuGetPackageRequest { PackageId = "LyraEuropa.Mail" }, Ct);
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        };
        await using (var refresh = host.Services.CreateAsyncScope())
            await refresh.ServiceProvider.GetRequiredService<IProjectNuGetPackageService>().RefreshAllAsync(Ct);

        Assert.Null(registry.DuringNextRead);
        var detail = await admin.GetFromJsonAsync<ProjectDetailDto>($"/api/Projects/{tenant.ProjectId}", IntegrationJsonOptions.Default, Ct);
        Assert.Equal("LyraEuropa.Mail", detail!.NuGetPackage!.PackageId);
        Assert.Equal(answered, detail.NuGetPackage.Version);
        Assert.Equal(state, detail.NuGetPackage.State);
    }

    /// <summary>nuget.org: the version it answers, or no answer at all when null. The answer is settled before
    /// <see cref="DuringNextRead"/> runs, as for a reading already on its way.</summary>
    private sealed class ScriptedRegistry : IPackageVersionResolver
    {
        public string? Latest { get; set; }
        public Func<Task>? DuringNextRead { get; set; }
        public int Calls { get; private set; }

        public Task<PackageResolveResult> ResolveLatestAsync(
            PackageFeedType feedType, string upstreamUrl, string packageName, CancellationToken ct = default) =>
            ResolveLatestListedNuGetAsync(packageName, ct);

        public async Task<PackageResolveResult> ResolveLatestListedNuGetAsync(string packageName, CancellationToken ct = default)
        {
            Calls++;
            var answer = Latest is { } version
                ? new PackageResolveResult(PackageResolveOutcome.Resolved, version, null)
                : new PackageResolveResult(PackageResolveOutcome.Error, null, null);
            if (DuringNextRead is { } during)
            {
                DuringNextRead = null;
                await during();
            }

            return answer;
        }

        public Task<PackageVersionListResult> ListVersionsAsync(
            PackageFeedType feedType, string upstreamUrl, string packageName, CancellationToken ct = default) =>
            Task.FromResult(new PackageVersionListResult(PackageResolveOutcome.Unsupported, []));
    }
}
