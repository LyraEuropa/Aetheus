// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Components.ExternalRepos;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static Aetheus.Back.IntegrationTests.ExternalRepoRepointHttpIntegrationTests;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// The refresh of an external repository's mirror, on demand and by the scheduled sweep: what it answers is what the database
/// keeps, and it never crosses a change of the repository's address. Real PostgreSQL and git (<see cref="LocalGitForge"/>).
/// </summary>
public sealed class ExternalRepoSyncIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly AetheusWebApplicationFactory _host = new(fixture.ConnectionString);
    private readonly string _owner = $"zz-sync-{Guid.NewGuid():N}"[..20];

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_StoresTheDefaultBranchTheLastPushAndTheContentItFound(bool scheduled)
    {
        var remote = LocalGitForge.Publish(_owner, "Widget", "develop");
        await using var factory = LocalGitForge.Serve(_host);
        var seed = await SeedAsync(factory.Services, _owner, "Widget");
        LocalGitForge.Git(remote, "branch", "-m", "develop", "main");
        await ChangeAsync(factory, async db =>
        {
            var row = await db.GitInternalRepos.Include(repo => repo.GitConnection).SingleAsync(repo => repo.Id == seed.MirrorId, Ct);
            (row.IsEmpty, row.LastPushAt) = (true, null);
            (row.GitConnection!.AutoSyncEnabled, row.GitConnection.LastFetchedAt) = (scheduled, null);
        });

        if (scheduled)
        {
            await SweepAsync(factory);
        }
        else
        {
            using var admin = await IntegrationUsers.AdminClientAsync(factory);
            using var response = await admin.PostAsync($"/api/external-repos/project/{seed.ProjectId}/sync", content: null, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("main", (await response.Content.ReadFromJsonAsync<ExternalRepoDto>(IntegrationJsonOptions.Default, Ct))!.DefaultBranch);
        }

        await using var scope = factory.Services.CreateAsyncScope();
        var stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>().GitInternalRepos.AsNoTracking()
            .Include(repo => repo.GitConnection).SingleAsync(repo => repo.Id == seed.MirrorId, Ct);
        Assert.Equal(("main", false), (stored.DefaultBranch, stored.IsEmpty));
        Assert.NotNull(stored.LastPushAt);
        Assert.NotNull(stored.GitConnection!.LastFetchedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repoint_WaitsForARefreshOfTheSameRepository(bool scheduled)
    {
        var pause = new Pause();
        await using var factory = LocalGitForge.Serve(_host, beforeNetwork: pause.PassAsync);
        var seed = await SeedDueAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        pause.Arm();
        var refresh = scheduled ? SweepAsync(factory) : SyncNowAsync(admin, seed);
        await pause.Reached.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        var repoint = RepointAsync(admin, seed);
        var ranTogether = await CompletesWithoutWaitingAsync(repoint);
        pause.Release();
        await refresh;
        await repoint;

        Assert.False(ranTogether, "The address changed while a refresh of the same mirror was running.");
        await AssertOnlyMirrorAsync(factory, seed, "lyra-widget");
    }

    /// <summary>The refresh read its rows, then waited for the change of address: what it read names a directory that is gone.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefreshThatWaitedForARepoint_NeverBringsTheFormerDirectoryBack(bool scheduled)
    {
        var pause = new Pause();
        await using var factory = LocalGitForge.Serve(_host, beforeNetwork: pause.PassAsync);
        var seed = await SeedDueAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        pause.Arm();
        var repoint = RepointAsync(admin, seed);
        await pause.Reached.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        var refresh = scheduled ? SweepAsync(factory) : SyncNowAsync(admin, seed);
        var ranTogether = await CompletesWithoutWaitingAsync(refresh);
        pause.Release();
        await repoint;
        await refresh;

        Assert.False(ranTogether, "A refresh of the mirror ran while its address was changing.");
        await AssertOnlyMirrorAsync(factory, seed, "lyra-widget");
    }

    /// <summary>A mirror of Omni.Widget that the next sweep refreshes, and Lyra.Widget to move it to.</summary>
    private async Task<Seed> SeedDueAsync(WebApplicationFactory<Program> factory)
    {
        LocalGitForge.Publish(_owner, "Omni.Widget", "main");
        LocalGitForge.Publish(_owner, "Lyra.Widget", "main");
        var seed = await SeedAsync(factory.Services, _owner, "Omni.Widget");
        await ChangeAsync(factory, async db =>
        {
            var row = await db.GitConnections.SingleAsync(row => row.Id == seed.ConnectionId, Ct);
            (row.AutoSyncEnabled, row.LastFetchedAt) = (true, null);
        });
        return seed;
    }

    /// <summary>Whether the operation ends by itself; false as soon as it is seen waiting for the lock.</summary>
    private async Task<bool> CompletesWithoutWaitingAsync(Task operation)
    {
        while (!operation.IsCompleted && !await IsALockAwaitedAsync()) await Task.Delay(20, Ct);
        return operation.IsCompleted;
    }

    private static async Task SyncNowAsync(HttpClient client, Seed seed)
    {
        using var response = await client.PostAsync($"/api/external-repos/project/{seed.ProjectId}/sync", content: null, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task SweepAsync(WebApplicationFactory<Program> factory) =>
        factory.Services.GetServices<IHostedService>().OfType<ExternalRepoSyncService>().Single().SyncDueMirrorsAsync(Ct);

    private async Task RepointAsync(HttpClient client, Seed seed)
    {
        using var response = await client.PutAsJsonAsync($"/api/external-repos/project/{seed.ProjectId}/address",
            new RepointExternalRepoRequest { RepositoryUrl = LocalGitForge.Url(_owner, "Lyra.Widget") }, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Whether a session of the test's database waits for a lock another one holds.</summary>
    private async Task<bool> IsALockAwaitedAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_locks WHERE locktype = 'advisory' AND NOT granted "
            + "AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))", connection);
        return (bool)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task AssertOnlyMirrorAsync(WebApplicationFactory<Program> factory, Seed seed, string slug)
    {
        var path = MirrorPath(factory, seed, slug);
        Assert.Equal([path], Directory.GetDirectories(Path.GetDirectoryName(path)!));
        await using var scope = factory.Services.CreateAsyncScope();
        var connection = await scope.ServiceProvider.GetRequiredService<AppDbContext>().GitConnections.AsNoTracking()
            .SingleAsync(row => row.Id == seed.ConnectionId, Ct);
        Assert.Equal((GitMirrorStatus.Ready, path), (connection.MirrorStatus, connection.MirrorPath));
    }

    /// <summary>Holds the first git command that is about to reach a remote after <see cref="Arm"/>.</summary>
    private sealed class Pause
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        public Task Reached => _reached.Task;

        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public void Release() => _released.SetResult();

        public async Task PassAsync()
        {
            if (Interlocked.Exchange(ref _armed, 0) == 0) return;
            _reached.SetResult();
            await _released.Task;
        }
    }
}
