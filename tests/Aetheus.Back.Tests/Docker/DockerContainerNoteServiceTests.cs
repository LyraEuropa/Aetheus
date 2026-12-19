// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Docker;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Docker;

/// <summary>
/// Recette R-80: the comment on a container that can reach the host is kept by container name on its server. It is
/// created, replaced and deleted (blank comment) by name, audited, and it survives a heartbeat that replaces the
/// server's container rows, the container coming back under a new id.
/// </summary>
public sealed class DockerContainerNoteServiceTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.Zero));
    private readonly AppDbContext _db;
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly DockerContainerNoteService _sut;

    public DockerContainerNoteServiceTests()
    {
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, _time);
        _sut = new DockerContainerNoteService(new DockerContainerNoteRepository(_db), _audit);
    }

    public void Dispose() => _db.Dispose();

    private async Task<int> AddServerAsync(string name, CancellationToken ct)
    {
        var server = new Server { Name = name, Hostname = name, Type = ServerType.Docker };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(ct);
        return server.Id;
    }

    private static DockerContainerNoteSaveRequest Note(string name, string comment) =>
        new() { ContainerName = name, Comment = comment };

    [Fact]
    public async Task Save_CreatesTheNoteByName_TrimmedAndAudited()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);

        var saved = await _sut.SaveNoteAsync(serverId, Note("atlas-prod-turn", "  HostNetwork pour coturn (TURN/UDP).  "), "admin", ct);

        Assert.NotNull(saved);
        Assert.Equal("HostNetwork pour coturn (TURN/UDP).", saved.Comment);
        Assert.Equal("admin", saved.UpdatedBy);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, saved.UpdatedAt);
        var notes = await _sut.GetNotesAsync(serverId, ct);
        Assert.Equal("HostNetwork pour coturn (TURN/UDP).", Assert.Single(notes).Comment);
        await _audit.Received(1).LogAsync("DockerContainerNoteSaved", "Server", serverId, "atlas-prod-turn", ct);
    }

    [Fact]
    public async Task Save_TwiceForTheSameName_ReplacesTheComment()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);
        await _sut.SaveNoteAsync(serverId, Note("buildx_buildkit_aetheus-agent0", "BuildKit"), "admin", ct);
        _time.Advance(TimeSpan.FromMinutes(5));

        await _sut.SaveNoteAsync(serverId, Note("buildx_buildkit_aetheus-agent0", "Builder BuildKit des pipelines, privilégié par le pilote."), "ops", ct);

        var note = Assert.Single(await _sut.GetNotesAsync(serverId, ct));
        Assert.Equal("Builder BuildKit des pipelines, privilégié par le pilote.", note.Comment);
        Assert.Equal("ops", note.UpdatedBy);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, note.UpdatedAt);
    }

    [Fact]
    public async Task Save_BlankComment_DeletesTheNoteAndAuditsTheDeletion()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);
        await _sut.SaveNoteAsync(serverId, Note("atlas-prod-turn", "coturn"), "admin", ct);

        var result = await _sut.SaveNoteAsync(serverId, Note("atlas-prod-turn", "   "), "admin", ct);

        Assert.Null(result);
        Assert.Empty(await _sut.GetNotesAsync(serverId, ct));
        await _audit.Received(1).LogAsync("DockerContainerNoteDeleted", "Server", serverId, "atlas-prod-turn", ct);
    }

    [Fact]
    public async Task Save_BlankCommentWithoutANote_ChangesNothingAndAuditsNothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);

        Assert.Null(await _sut.SaveNoteAsync(serverId, Note("atlas-prod-turn", string.Empty), "admin", ct));

        await _audit.DidNotReceive().LogAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("-rf")]
    [InlineData("name with space")]
    [InlineData("a;b")]
    public async Task Save_InvalidContainerName_IsRefused(string name)
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);

        await Assert.ThrowsAsync<BadRequestException>(() => _sut.SaveNoteAsync(serverId, Note(name, "x"), "admin", ct));
        Assert.Empty(await _sut.GetNotesAsync(serverId, ct));
    }

    [Fact]
    public async Task Save_CommentLongerThanTheLimit_IsRefused()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);
        var tooLong = new string('x', DockerContainerNoteLimits.CommentMaxLength + 1);

        await Assert.ThrowsAsync<BadRequestException>(() => _sut.SaveNoteAsync(serverId, Note("atlas-prod-turn", tooLong), "admin", ct));
        Assert.Empty(await _sut.GetNotesAsync(serverId, ct));
    }

    [Fact]
    public async Task Notes_AreKeptPerServer()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = await AddServerAsync("atlas-prod", ct);
        var second = await AddServerAsync("docker-5", ct);
        await _sut.SaveNoteAsync(first, Note("web", "first"), "admin", ct);
        await _sut.SaveNoteAsync(second, Note("web", "second"), "admin", ct);

        Assert.Equal("first", Assert.Single(await _sut.GetNotesAsync(first, ct)).Comment);
        Assert.Equal("second", Assert.Single(await _sut.GetNotesAsync(second, ct)).Comment);
    }

    [Fact]
    public async Task Note_SurvivesAHeartbeatThatReplacesTheContainerRows()
    {
        var ct = TestContext.Current.CancellationToken;
        var serverId = await AddServerAsync("atlas-prod", ct);
        var servers = HeartbeatService();
        await servers.ProcessHeartbeatAsync(serverId, Heartbeat("aaaaaaaaaaaa"), ct);
        _db.ChangeTracker.Clear();
        await _sut.SaveNoteAsync(serverId, Note("atlas-prod-turn", "HostNetwork pour coturn."), "admin", ct);
        _db.ChangeTracker.Clear();

        // The container is recreated by a deployment: same name, new id; the heartbeat replaces the rows.
        await servers.ProcessHeartbeatAsync(serverId, Heartbeat("bbbbbbbbbbbb"), ct);
        _db.ChangeTracker.Clear();

        var container = Assert.Single(await _db.DockerContainers.Where(c => c.ServerId == serverId).ToListAsync(ct));
        Assert.Equal("bbbbbbbbbbbb", container.ContainerId);
        var note = Assert.Single(await _sut.GetNotesAsync(serverId, ct));
        Assert.Equal(("atlas-prod-turn", "HostNetwork pour coturn."), (note.ContainerName, note.Comment));
    }

    private ServerService HeartbeatService()
    {
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(Substitute.For<IHubClients>());
        return new ServerService(new ServerRepository(_db, _time), new ServerHeartbeatRepository(_db), hub, alertHub,
            Substitute.For<IAuditService>(), Substitute.For<Aetheus.Back.Components.Tasks.ITaskService>(),
            Options.Create(new BackgroundServicesOptions()), _time, Substitute.For<IDbTransactionScope>());
    }

    private static ServerHeartbeatDto Heartbeat(string containerId) => new()
    {
        AgentVersion = "1.7.28",
        Docker = new DockerDataDto
        {
            Containers =
            [
                new DockerContainerDto
                {
                    ContainerId = containerId, Name = "atlas-prod-turn", Image = "coturn/coturn:4", State = "running",
                    Project = "atlas-prod", SecurityInspected = true, Risks = DockerContainerRisks.HostNetwork
                }
            ]
        }
    };
}
