// SPDX-License-Identifier: EUPL-1.2
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Servers.Events;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Aetheus.Back.Services;
using Aetheus.Back.Services.DomainEvents;
using Aetheus.Shared.Components.Servers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// One Linux host with a daily reboot at 02:05 Paris, followed from its order to the word of its agent. The real scheduler,
/// heartbeat, confirmation, reader, claim and withdrawal run over an in-memory database and a fake clock, which is the
/// backend's; no host is ever rebooted.
/// </summary>
public abstract class ServerRebootOrderTestBase : IDisposable
{
    // 02:05 Paris is 01:05 UTC in December.
    protected static readonly DateTime Evening = new(2026, 12, 20, 23, 0, 0, DateTimeKind.Utc);
    protected static readonly DateTime Reboot = new(2026, 12, 21, 1, 5, 0, DateTimeKind.Utc);
    protected const string Session = "agent-1";

    private readonly string _database = Guid.NewGuid().ToString();
    private readonly List<AppDbContext> _contexts = [];
    /// <summary>The runs the scheduler cut so far.</summary>
    protected List<(int RunId, string Reason)> CutRuns { get; } = [];

    /// <summary>The runs whose cancellation fails.</summary>
    protected HashSet<int> UncancellableRuns { get; } = [];

    protected IAuditService Audit { get; } = Substitute.For<IAuditService>();

    private protected RecordingLogger<ServerRebootWorkCutter> CutLogger { get; } = new();

    private readonly IDomainEventDispatcher _events = Substitute.For<IDomainEventDispatcher>();
    private AgentRestartRegistry _restarts;
    private int _processes = 1;

    protected ServerRebootOrderTestBase()
    {
        Db = NewContext();
        _restarts = new AgentRestartRegistry(Clock);
    }

    protected FakeTimeProvider Clock { get; } = new(new DateTimeOffset(Evening, TimeSpan.Zero));

    protected AppDbContext Db { get; private set; }

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected static string AllCapabilities { get; } = Capabilities(_ => true);

    protected static string Capabilities(Func<string, bool> declared) => JsonSerializer.Serialize(Enum.GetValues<OperationKind>()
        .Select(AgentCapabilities.RequiredFor).OfType<string>().Distinct().Where(declared));

    public void Dispose()
    {
        _contexts.ForEach(context => context.Dispose());
        GC.SuppressFinalize(this);
    }

    protected AppDbContext NewContext()
    {
        var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, Clock);
        _contexts.Add(context);
        return context;
    }

    /// <summary>The backend starts again: nothing it kept in memory is left.</summary>
    protected void RestartBackend()
    {
        Db = NewContext();
        _restarts = new AgentRestartRegistry(Clock);
    }

    protected void At(DateTime utc) => Clock.SetUtcNow(new DateTimeOffset(utc, TimeSpan.Zero));

    protected async Task<int> SeedAsync()
    {
        var server = new Server
        {
            Name = "zz-vps-01",
            Hostname = "zz-vps-01",
            OrganizationId = 1,
            OsType = OsType.Linux,
            Status = ServerStatus.Online,
            AgentSessionId = Session,
            AgentProtocolVersion = AgentProtocol.MaximumSupportedVersion,
            AgentCapabilitiesJson = AllCapabilities
        };
        Db.Servers.Add(server);
        await Db.SaveChangesAsync(Ct);
        await ReadHostAsync(server.Id, Clock.GetUtcNow().UtcDateTime);
        await SaveScheduleAsync(server.Id);
        return server.Id;
    }

    protected async Task SaveScheduleAsync(int serverId)
    {
        await Service().SaveAsync(serverId,
            new SaveServerRebootScheduleRequest { Hour = 2, Minute = 5, TimeZoneId = "Europe/Paris", Enabled = true }, "admin", Ct);
        Db.ChangeTracker.Clear();
    }

    private ServerRebootScheduleService Service() => new(new ServerRebootRepository(Db), Substitute.For<IAuditService>(), Clock);

    protected async Task<ServerRebootSchedule> PassAsync(DateTime utc)
    {
        At(utc);
        await RunSchedulerAsync(Db);
        Db.ChangeTracker.Clear();
        return await ScheduleAsync();
    }

    /// <summary>A scheduler pass of the backend that owns <paramref name="db"/>, which may track what it read earlier.</summary>
    protected async Task RunSchedulerAsync(AppDbContext db)
    {
        var refuser = new UnexecutableTaskRefuser(new TaskRepository(db, Clock), Substitute.For<IHubContext<PipelineHub>>(),
            Substitute.For<IHubContext<ServerHub>>(), Substitute.For<IDomainEventDispatcher>(), Clock, NullLogger<UnexecutableTaskRefuser>.Instance);
        await new ServerRebootScheduler(new ServerRebootRepository(db), Substitute.For<ITaskService>(), Substitute.For<IAuditService>(),
            Clock, _events, refuser, CutsOf(db).Cutter(Audit, CutLogger), NullLogger<ServerRebootScheduler>.Instance).RunOnceAsync(Ct);
    }

    private RebootCutDouble CutsOf(AppDbContext db)
    {
        var cuts = new RebootCutDouble(db, Clock, CutRuns);
        cuts.Broken.UnionWith(UncancellableRuns);
        return cuts;
    }

    protected Task<ServerRebootSchedule> ScheduleAsync() => Db.ServerRebootSchedules.AsNoTracking().SingleAsync(Ct);

    protected Task<int> OrdersAsync() => Db.Tasks.CountAsync(task => task.Operation == OperationKind.ServerReboot, Ct);

    protected List<ScheduledRebootSkippedEvent> Alerts() =>
        [.. _events.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<ScheduledRebootSkippedEvent>()];

    /// <summary>The order of 01:05:30, handed to the agent of <see cref="Session"/> and, when asked, started by it.</summary>
    protected async Task<int> OrderedAsync(bool claimed = true, bool started = true)
    {
        var order = (await PassAsync(Reboot.AddSeconds(30))).LastTaskId!.Value;
        await ChangeAsync(order, task =>
        {
            if (claimed)
            {
                task.Status = TaskExecutionStatus.Assigned;
                task.AssignedAt = Reboot.AddSeconds(35);
                task.AssignedAgentSessionId = Session;
            }

            if (started)
            {
                task.Status = TaskExecutionStatus.Running;
                task.StartedAt = Reboot.AddSeconds(36);
            }
        });
        return order;
    }

    protected async Task ChangeAsync(int taskId, Action<ServerTask> change)
    {
        change(await Db.Tasks.SingleAsync(task => task.Id == taskId, Ct));
        await Db.SaveChangesAsync(Ct);
        Db.ChangeTracker.Clear();
    }

    protected async Task ChangeServerAsync(int serverId, Action<Server> change)
    {
        change(await Db.Servers.SingleAsync(server => server.Id == serverId, Ct));
        await Db.SaveChangesAsync(Ct);
        Db.ChangeTracker.Clear();
    }

    protected Task EndAsync(int taskId, DateTime at, TaskExecutionStatus status, string? code = null, string? reason = null) =>
        ChangeAsync(taskId, task =>
        {
            task.Status = status;
            task.FailureCode = code;
            task.FailureReason = reason;
            task.CompletedAt = at;
        });

    protected Task RefuseAsync(int taskId, DateTime at, RebootOrderRefusal refusal) =>
        EndAsync(taskId, at, TaskExecutionStatus.Failed, TaskFailureCodes.RebootRefused, refusal.ToString());

    /// <summary>A heartbeat with a new clean reading of the host, received at <paramref name="at"/>.</summary>
    /// <param name="agentAheadMinutes">How far the agent's clock runs ahead of the backend's.</param>
    protected Task ReadHostAsync(int serverId, DateTime at, string? session = null, double agentAheadMinutes = 0) =>
        ChangeServerAsync(serverId, server =>
        {
            MachineRebootRecorder.Record(server, new ServerHeartbeatDto
            {
                MachineReboots = new MachineRebootDataDto
                {
                    Collected = true,
                    RebootRequired = false,
                    CollectedAtUtc = at.AddMinutes(agentAheadMinutes)
                }
            }, at);
            server.LastHeartbeat = at;
            server.AgentSessionId = session ?? server.AgentSessionId;
        });

    /// <summary>The first heartbeat of a new agent process, through the real processor.</summary>
    /// <param name="hostRebooted">What its boot ids say; null: it has none to compare.</param>
    /// <returns>The session of that process.</returns>
    protected async Task<string> ComeBackAsync(int serverId, DateTime at, bool? hostRebooted)
    {
        At(at);
        var session = $"agent-{++_processes}";
        var hub = Substitute.For<IHubContext<ServerHub>>();
        hub.Clients.Returns(Substitute.For<IHubClients>());
        var alertHub = Substitute.For<IHubContext<AlertHub>>();
        alertHub.Clients.Returns(Substitute.For<IHubClients>());
        await new ServerService(new ServerRepository(Db, Clock), new ServerHeartbeatRepository(Db), hub, alertHub,
            Substitute.For<IAuditService>(), Substitute.For<ITaskService>(), Options.Create(new BackgroundServicesOptions()), Clock,
            Substitute.For<IDbTransactionScope>(), restartRegistry: _restarts).ProcessHeartbeatAsync(serverId, new ServerHeartbeatDto
            {
                AgentVersion = "1.0.0",
                AgentSessionId = session,
                AgentProtocolVersion = AgentProtocol.MaximumSupportedVersion,
                AgentCapabilities = JsonSerializer.Deserialize<List<string>>(AllCapabilities)!,
                PreviousExit = new AgentExitReportDto
                {
                    Kind = AgentExitKinds.Stopped,
                    OccurredAtUtc = at.AddMinutes(-2),
                    PreviousBootId = hostRebooted is null ? null : "boot-1",
                    BootId = hostRebooted == false ? "boot-1" : "boot-2"
                }
            }, Ct);
        Db.ChangeTracker.Clear();
        // The poller of the new process takes the lease of the one that is gone.
        await ChangeServerAsync(serverId, server => server.AgentSessionLeaseExpiresAt = null);
        return session;
    }

    protected Task<string?> WaitAsync(int serverId, int? runId = null) => Reader().FindRebootWaitAsync(serverId, Ct, runId);

    protected Task<bool> AwayAsync(params int[] serverIds) => Reader().IsAnyAwayForPlannedRebootAsync(serverIds, Ct);

    private ServerRebootProgressReader Reader() => new(new ServerRebootRepository(Db), Clock);

    protected async Task<bool> ConfirmAsync(int serverId, int taskId)
    {
        var answer = await Service().ConfirmOrderAsync(serverId, taskId, Ct);
        Db.ChangeTracker.Clear();
        return answer.Allowed;
    }

    protected async Task<List<ServerTask>> ClaimTasksAsync(int serverId, string session)
    {
        var claimed = await new TaskRepository(Db, Clock).ClaimPendingTasksAsync(serverId, 10, session, ct: Ct);
        Db.ChangeTracker.Clear();
        return claimed;
    }
}
