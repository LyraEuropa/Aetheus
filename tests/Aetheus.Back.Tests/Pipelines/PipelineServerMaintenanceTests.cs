// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Pipelines;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>
/// O-36 (finding G1 of 2026-12-13): no stage goes to a runner while its system updates before the reboot are queued or
/// run. The query over an in-memory database (the rule, not the SQL), and the real stage selector over a substituted
/// runner reader.
/// </summary>
public sealed class PipelineServerMaintenanceTests : IDisposable
{
    private const int RunId = 9;
    private const int Runner = 3;

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Pending, true)]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Assigned, true)]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Running, true)]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Success, false)]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Timeout, false)]
    [InlineData(OperationKind.PipelineDeploy, TaskExecutionStatus.Running, false)]
    public async Task A_runner_is_under_maintenance_while_its_update_order_is_open(OperationKind kind, TaskExecutionStatus status, bool expected)
    {
        _db.Servers.Add(NewRunner(Runner, "runner", systemUpdateRunning: false));
        _db.Servers.Add(NewRunner(Runner + 1, "other", systemUpdateRunning: false));
        _db.Tasks.Add(new ServerTask { ServerId = Runner, Name = "x", Operation = kind, Status = status });
        _db.Tasks.Add(new ServerTask { ServerId = Runner + 1, Name = "other", Operation = OperationKind.SystemUpdateBeforeReboot, Status = TaskExecutionStatus.Running });
        await _db.SaveChangesAsync(Ct);

        var resolver = new PipelineServerResolver(_db);
        Assert.Equal(expected, await resolver.IsUnderMaintenanceAsync(Runner, Ct));
        // The same rule when the state is read with the runner itself (one statement for the dispatch).
        Assert.Equal(expected, (await resolver.FindOnlineRunnerByIdAsync(Runner, ct: Ct))?.UnderMaintenance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stage_is_not_dispatched_to_a_runner_under_maintenance_it_waits(bool updating)
    {
        var targets = Substitute.For<IPipelineRunnerTargetReader>();
        targets.IsExternalImportRunAsync(RunId, Arg.Any<CancellationToken>()).Returns(false);
        targets.FindCandidateTargetServerIdsAsync(
                Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<OsType>(),
                Arg.Any<int?>(), Arg.Any<bool>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns([Runner]);
        // O-36: the affinity runner comes with its maintenance state, read in the same statement.
        targets.FindOnlineRunnerByIdAsync(Runner, Arg.Any<OsType>(), Arg.Any<CancellationToken>())
            .Returns(new OnlineRunner(new Server { Id = Runner, Name = "runner", Hostname = "runner" }, updating));
        var selector = new PipelineReadyStageServerSelector(targets, new PipelineDispatchServerResolver(targets), NullLogger.Instance);

        var resolution = await selector.ResolveAsync(
            RunId, "Build", new PipelineStageDefinition { Name = "Build" }, [], 4, false, Runner, 7, Ct);

        if (updating)
        {
            Assert.Null(resolution.Server);
            Assert.True(resolution.RunnerTemporarilyUnavailable, "the run waits, it does not fail");
            Assert.Null(resolution.Reason);
            Assert.Equal("Stage 'Build' waits: system updates run on 'runner' before its scheduled reboot.", resolution.WaitingReason);
        }
        else
        {
            Assert.Equal(Runner, resolution.Server?.Id);
        }
    }

    [Fact]
    public async Task A_runner_is_under_maintenance_while_its_agent_says_the_update_unit_runs_after_the_order_closed()
    {
        // G1 after an agent restart: the order closed without a report (timed out), apt still runs.
        _db.Servers.Add(NewRunner(Runner, "runner", systemUpdateRunning: true));
        _db.Tasks.Add(new ServerTask { ServerId = Runner, Name = "x", Operation = OperationKind.SystemUpdateBeforeReboot, Status = TaskExecutionStatus.Timeout });
        await _db.SaveChangesAsync(Ct);

        var resolver = new PipelineServerResolver(_db);
        Assert.True(await resolver.IsUnderMaintenanceAsync(Runner, Ct));
        Assert.True((await resolver.FindOnlineRunnerByIdAsync(Runner, ct: Ct))?.UnderMaintenance);
    }

    [Theory]
    [InlineData(false, true)]  // an open update order
    [InlineData(true, false)]  // the update unit still running after the order closed
    public async Task A_free_choice_goes_to_another_runner_and_the_reboot_guard_does_not_count_the_updating_one(
        bool unitRunning, bool openOrder)
    {
        // The updating runner is the least loaded and the lowest id: without the rule it would be chosen.
        _db.Servers.Add(NewRunner(Runner, "updating", systemUpdateRunning: unitRunning));
        _db.Servers.Add(NewRunner(Runner + 1, "free", systemUpdateRunning: false));
        if (openOrder)
            _db.Tasks.Add(new ServerTask { ServerId = Runner, Name = "x", Operation = OperationKind.SystemUpdateBeforeReboot, Status = TaskExecutionStatus.Running });
        _db.Tasks.Add(new ServerTask { ServerId = Runner + 1, Name = "build", Operation = OperationKind.PipelineDeploy, Status = TaskExecutionStatus.Running });
        await _db.SaveChangesAsync(Ct);
        var resolver = new PipelineServerResolver(_db);
        var needs = new RunnerPlacementNeeds(OsType.Unknown, false, false, false);

        Assert.Equal(Runner + 1, (await resolver.FindAnyOnlineRunnerAsync(7, ct: Ct))?.Id);
        Assert.Equal(Runner + 1, (await resolver.FindOnlineRunnerAmongAsync([Runner, Runner + 1], needs, Ct))?.Id);
        Assert.Equal([Runner + 1], await resolver.FilterAvailableRunnerIdsAsync([Runner, Runner + 1], needs, Ct));
        // A stage bound to the updating runner still finds it, and waits there (the selector's maintenance wait).
        Assert.Equal(Runner, (await resolver.FindOnlineServerByIdAsync(Runner, ct: Ct))?.Id);
    }

    [Fact]
    public async Task Once_the_update_is_over_the_runner_is_chosen_again()
    {
        _db.Servers.Add(NewRunner(Runner, "updated", systemUpdateRunning: false));
        _db.Tasks.Add(new ServerTask { ServerId = Runner, Name = "x", Operation = OperationKind.SystemUpdateBeforeReboot, Status = TaskExecutionStatus.Success });
        await _db.SaveChangesAsync(Ct);

        Assert.Equal(Runner, (await new PipelineServerResolver(_db).FindAnyOnlineRunnerAsync(7, ct: Ct))?.Id);
    }

    private static Server NewRunner(int id, string name, bool systemUpdateRunning) => new()
    {
        Id = id,
        Name = name,
        Hostname = name,
        OrganizationId = 7,
        Status = ServerStatus.Online,
        OsType = OsType.Linux,
        PipelineRunnerEnabled = true,
        Tags = "[]",
        SystemUpdateRunning = systemUpdateRunning,
        AgentProtocolVersion = AgentProtocol.CurrentVersion,
        AgentCapabilitiesJson = JsonSerializer.Serialize(new[] { AgentCapabilities.PipelineBuild, AgentCapabilities.PosixShell })
    };
}
