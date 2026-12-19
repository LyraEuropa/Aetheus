// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Aetheus.Back.Tests;

/// <summary>
/// R-30: an agent whose single build lease is held asks the claim to leave build-role steps Pending, so the
/// free slot goes to the non-build work queued behind them instead of to a build that would only wait for
/// the lease and be handed back on every poll.
/// </summary>
public sealed class TaskRepositoryBuildWorkClaimTests : IDisposable
{
    private const string SessionId = "11111111111111111111111111111111";
    private const int BuildTaskId = 1;
    private const int ShellTaskId = 2;

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);
    private readonly EncryptionService _encryption = NewEncryption();

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(true, ShellTaskId, BuildTaskId)]
    [InlineData(false, BuildTaskId, ShellTaskId)]
    public async Task ClaimPendingTasksAsync_WithTheBuildLeaseBusy_LeavesTheOlderBuildStepPending(
        bool excludeBuildWork, int expectedClaimedId, int expectedPendingId)
    {
        var ct = TestContext.Current.CancellationToken;
        _db.Servers.Add(new Server
        {
            Id = 1,
            Name = "runner",
            Hostname = "runner",
            Status = ServerStatus.Online,
            AgentProtocolVersion = AgentProtocol.CurrentVersion,
            AgentCapabilitiesJson = $"[\"{AgentCapabilities.ShellExecution}\"]"
        });
        _db.Tasks.AddRange(
            new ServerTask
            {
                Id = BuildTaskId,
                ServerId = 1,
                Name = "Run project CI commands",
                Command = "dotnet test",
                Status = TaskExecutionStatus.Pending,
                // Stored as the dispatcher stores it: encrypted at rest.
                EnvironmentVariables = TaskEnvProtection.Protect(
                    _encryption, "{\"AETHEUS_EXECUTION_ROLE\":\"build\",\"WORKSPACE\":\"/w/1\"}"),
                CreatedAt = new DateTime(2026, 11, 22, 8, 0, 0, DateTimeKind.Utc)
            },
            new ServerTask
            {
                Id = ShellTaskId,
                ServerId = 1,
                Name = "Publish the release notes",
                Command = "echo done",
                Status = TaskExecutionStatus.Pending,
                EnvironmentVariables = TaskEnvProtection.Protect(_encryption, "{\"WORKSPACE\":\"/w/2\"}"),
                CreatedAt = new DateTime(2026, 11, 22, 8, 5, 0, DateTimeKind.Utc)
            });
        await _db.SaveChangesAsync(ct);
        var repository = new TaskRepository(_db, TimeProvider.System, _encryption);

        var claimed = await repository.ClaimPendingTasksAsync(
            1, take: 1, agentSessionId: SessionId, excludeBuildWork: excludeBuildWork, ct: ct);

        Assert.Equal(expectedClaimedId, Assert.Single(claimed).Id);
        Assert.Equal(TaskExecutionStatus.Assigned, (await _db.Tasks.FindAsync([expectedClaimedId], ct))!.Status);
        Assert.Equal(TaskExecutionStatus.Pending, (await _db.Tasks.FindAsync([expectedPendingId], ct))!.Status);
    }

    // R-57 (2026-11-24, build-host-01.example): an agent that does not send excludeBuildWork runs a long build-role step;
    // the oldest Pending step is another build-role step that would only wait for the lease and be handed back
    // on every poll. The free slot must go to the non-build step queued behind it.
    [Fact]
    public async Task ClaimPendingTasksAsync_WhileTheSessionRunsABuild_GivesTheFreeSlotToTheNonBuildStep()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner();
        AddTask(10, TaskExecutionStatus.Running, build: true, minute: 0, assignedSession: SessionId);
        AddTask(11, TaskExecutionStatus.Pending, build: true, minute: 1);
        AddTask(12, TaskExecutionStatus.Pending, build: true, minute: 2);
        AddTask(13, TaskExecutionStatus.Pending, build: false, minute: 3);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 1, agentSessionId: SessionId, ct: ct);

        Assert.Equal(13, Assert.Single(claimed).Id);
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(11, ct));
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(12, ct));
    }

    // The agent has one build lease: with it free and two slots, a second build-role step in the same claim would
    // only wait for the first one, so the second slot goes to the non-build step.
    [Fact]
    public async Task ClaimPendingTasksAsync_WithTheLeaseFree_HandsOutOneBuildStepPerClaim()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner();
        AddTask(20, TaskExecutionStatus.Pending, build: true, minute: 0);
        AddTask(21, TaskExecutionStatus.Pending, build: true, minute: 1);
        AddTask(22, TaskExecutionStatus.Pending, build: false, minute: 2);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 2, agentSessionId: SessionId, ct: ct);

        Assert.Equal([20, 22], claimed.Select(task => task.Id));
        Assert.Equal(TaskExecutionStatus.Pending, await StatusAsync(21, ct));
    }

    // No starvation the other way: once the session's build ended, the build-role step that waited keeps its place
    // in the queue and goes before the newer non-build work.
    [Fact]
    public async Task ClaimPendingTasksAsync_OnceTheBuildEnded_TheWaitingBuildGoesBeforeNewerWork()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner();
        AddTask(30, TaskExecutionStatus.Success, build: true, minute: 0, assignedSession: SessionId);
        AddTask(31, TaskExecutionStatus.Pending, build: true, minute: 1);
        AddTask(32, TaskExecutionStatus.Pending, build: false, minute: 2);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 1, agentSessionId: SessionId, ct: ct);

        Assert.Equal(31, Assert.Single(claimed).Id);
    }

    // A build left Running by a previous agent process holds no lease of the current one.
    [Fact]
    public async Task ClaimPendingTasksAsync_ABuildOfAnotherSession_DoesNotHoldTheLease()
    {
        var ct = TestContext.Current.CancellationToken;
        AddRunner();
        AddTask(40, TaskExecutionStatus.Running, build: true, minute: 0, assignedSession: "22222222222222222222222222222222");
        AddTask(41, TaskExecutionStatus.Pending, build: true, minute: 1);
        AddTask(42, TaskExecutionStatus.Pending, build: false, minute: 2);
        await _db.SaveChangesAsync(ct);

        var claimed = await NewRepository().ClaimPendingTasksAsync(1, take: 1, agentSessionId: SessionId, ct: ct);

        Assert.Equal(41, Assert.Single(claimed).Id);
    }

    private TaskRepository NewRepository() => new(_db, TimeProvider.System, _encryption);

    private async Task<TaskExecutionStatus> StatusAsync(int id, CancellationToken ct) =>
        (await _db.Tasks.FindAsync([id], ct))!.Status;

    private void AddRunner() => _db.Servers.Add(new Server
    {
        Id = 1,
        Name = "runner",
        Hostname = "runner",
        Status = ServerStatus.Online,
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        AgentCapabilitiesJson = $"[\"{AgentCapabilities.ShellExecution}\"]"
    });

    private void AddTask(int id, TaskExecutionStatus status, bool build, int minute, string? assignedSession = null) =>
        _db.Tasks.Add(new ServerTask
        {
            Id = id,
            ServerId = 1,
            Name = build ? $"build step {id}" : $"shell step {id}",
            Command = build ? "dotnet test" : "echo done",
            Status = status,
            AssignedAgentSessionId = assignedSession,
            EnvironmentVariables = TaskEnvProtection.Protect(
                _encryption,
                build ? "{\"AETHEUS_EXECUTION_ROLE\":\"build\"}" : "{\"WORKSPACE\":\"/w\"}"),
            CreatedAt = new DateTime(2026, 11, 24, 0, 30, 0, DateTimeKind.Utc).AddMinutes(minute)
        });

    private static EncryptionService NewEncryption()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:EncryptionKey"] = "test-encryption-key-for-build-claims!"
            })
            .Build();
        var environment = Substitute.For<IHostEnvironment>();
        environment.EnvironmentName = Environments.Development;
        return new EncryptionService(config, environment);
    }
}
