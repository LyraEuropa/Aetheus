// SPDX-License-Identifier: EUPL-1.2
using System.Security.Claims;
using System.Text.Json;
using Aetheus.Back.Components.Audit;
using Aetheus.Back.Components.Servers;
using Aetheus.Back.Components.Tasks;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Exceptions;
using Aetheus.Back.Services;
using Aetheus.Shared.Components.Servers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace Aetheus.Back.Tests.Servers;

/// <summary>
/// R15-8: "Mettre à jour le serveur" orders the O-36 system update task from the server page, over the real repository and
/// an in-memory database (the decisions are exercised, not the SQL), with a fake clock. Nothing reaches an agent: the order
/// is a row and a substituted queue notification.
/// </summary>
public sealed class ServerSystemUpdateRequestTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

    private readonly DbContextOptions<AppDbContext> _options;
    private readonly AppDbContext _db;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(Now));
    private readonly ITaskService _tasks = Substitute.For<ITaskService>();
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly ServerSystemUpdateRequestService _sut;
    private readonly ServerRebootScheduleService _schedules;

    public ServerSystemUpdateRequestTests()
    {
        _options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _db = new AppDbContext(_options);
        var repository = new ServerRebootRepository(_db);
        _sut = new ServerSystemUpdateRequestService(repository, _tasks, _audit, _clock,
            new RecordingLogger<ServerSystemUpdateRequestService>());
        _schedules = new ServerRebootScheduleService(repository, _audit, _clock);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<int> SeedAsync(
        string capabilities = $"[\"{AgentCapabilities.HostSystemUpdate}\"]",
        OsType osType = OsType.Linux, MachineRebootDataDto? reading = null)
    {
        var server = new Server
        {
            Name = "vps-1",
            Hostname = "vps-1",
            OrganizationId = 1,
            Status = ServerStatus.Online,
            OsType = osType,
            AgentCapabilitiesJson = capabilities,
            MachineRebootJson = reading is null ? null : JsonSerializer.Serialize(reading)
        };
        _db.Servers.Add(server);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        return server.Id;
    }

    private async Task SeedTaskAsync(int serverId, OperationKind operation, TaskExecutionStatus status, string name, int? runId = null)
    {
        _db.Tasks.Add(new ServerTask { ServerId = serverId, Name = name, Status = status, Operation = operation, PipelineRunId = runId });
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
    }

    private Task<List<ServerTask>> OrdersAsync(int serverId) =>
        _db.Tasks.AsNoTracking()
            .Where(task => task.ServerId == serverId && task.Operation == OperationKind.SystemUpdateBeforeReboot)
            .ToListAsync(Ct);

    [Fact]
    public async Task An_idle_linux_server_with_the_grant_gets_the_o36_task_with_a_short_deadline_and_the_on_demand_marker()
    {
        var serverId = await SeedAsync();

        var ordered = await _sut.OrderAsync(serverId, "alice", Ct);

        var order = Assert.Single(await OrdersAsync(serverId));
        Assert.Equal(order.Id, ordered.TaskId);
        Assert.Equal(ServerTaskNames.SystemUpdateOnDemand, order.Name);
        Assert.Equal(TaskExecutionStatus.Pending, order.Status);
        Assert.Equal("-", order.Command);
        Assert.Equal(ServerSystemUpdateOrder.TimeoutSeconds, order.TimeoutSeconds);
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(order.EnvironmentVariables)!;
        Assert.Equal("1", env[ServerSystemUpdateOrder.OnDemandEnvVar]);
        Assert.Equal(Now.AddMinutes(ServerSystemUpdateOrder.OnDemandStartWindowMinutes),
            DateTime.Parse(env[ServerSystemUpdateOrder.NotAfterEnvVar], System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal));
        Assert.False(env.ContainsKey(ServerSystemUpdateOrder.OccurrenceEnvVar));
        await _tasks.Received(1).NotifyTaskQueuedAsync(Arg.Is<ServerTask>(t => t.Id == order.Id), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _audit.Received(1).LogAsync("ServerSystemUpdateRequested", ServerRebootScheduleService.AuditEntity, serverId,
            Arg.Is<string>(d => d.Contains("alice", StringComparison.Ordinal)), Arg.Any<CancellationToken>());
        // No reboot order is ever created by it.
        Assert.False(await _db.Tasks.AnyAsync(task => task.Operation == OperationKind.ServerReboot, Ct));
    }

    [Fact]
    public async Task A_windows_server_is_refused_with_its_code()
    {
        var serverId = await SeedAsync(osType: OsType.Windows);

        var refusal = await Assert.ThrowsAsync<BadRequestException>(() => _sut.OrderAsync(serverId, "alice", Ct));

        Assert.Equal(ServerSystemUpdateErrorCodes.WindowsServer, refusal.Code);
        Assert.Empty(await OrdersAsync(serverId));
    }

    [Fact]
    public async Task An_agent_without_the_update_grant_is_refused()
    {
        var serverId = await SeedAsync(capabilities: $"[\"{AgentCapabilities.HostReboot}\"]");

        var refusal = await Assert.ThrowsAsync<BadRequestException>(() => _sut.OrderAsync(serverId, "alice", Ct));

        Assert.Equal(ServerSystemUpdateErrorCodes.NotGranted, refusal.Code);
        Assert.Empty(await OrdersAsync(serverId));
    }

    [Theory]
    [InlineData(OperationKind.PipelineDeploy, TaskExecutionStatus.Running, "Build - web")]
    [InlineData(OperationKind.ServerReboot, TaskExecutionStatus.Pending, ServerTaskNames.ScheduledReboot)]
    [InlineData(OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Assigned, ServerTaskNames.SystemUpdateOnDemand)]
    public async Task Any_open_task_on_the_server_refuses_the_order(OperationKind operation, TaskExecutionStatus status, string name)
    {
        var serverId = await SeedAsync();
        await SeedTaskAsync(serverId, operation, status, name);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.OrderAsync(serverId, "alice", Ct));

        Assert.Equal(ServerSystemUpdateErrorCodes.ServerBusy, refusal.Code);
        Assert.Contains(name, refusal.Message, StringComparison.Ordinal);
        Assert.False(await _db.Tasks.AnyAsync(task => task.Name == ServerTaskNames.SystemUpdateOnDemand && task.Status == TaskExecutionStatus.Pending, Ct));
    }

    [Fact]
    public async Task An_unfinished_run_that_used_the_server_refuses_the_order()
    {
        var serverId = await SeedAsync();
        var pipeline = new Pipeline { Name = "atlas-candidate" };
        _db.Pipelines.Add(pipeline);
        await _db.SaveChangesAsync(Ct);
        var run = new PipelineRun { PipelineId = pipeline.Id, Status = PipelineStatus.Running };
        _db.PipelineRuns.Add(run);
        await _db.SaveChangesAsync(Ct);
        _db.ChangeTracker.Clear();
        // Its task on this server is done, but the run goes on: its next stage may land there.
        await SeedTaskAsync(serverId, OperationKind.PipelineDeploy, TaskExecutionStatus.Success, "Build - web", run.Id);

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.OrderAsync(serverId, "alice", Ct));

        Assert.Equal(ServerSystemUpdateErrorCodes.ServerBusy, refusal.Code);
        Assert.Empty(await OrdersAsync(serverId));
    }

    [Theory]
    [InlineData("apt-get (pid 812) holds the dpkg lock", false)]
    [InlineData(null, true)]
    public async Task Packages_being_installed_refuse_the_order(string? activity, bool unitRunning)
    {
        var serverId = await SeedAsync(reading: new MachineRebootDataDto
        {
            Collected = true,
            PackageActivity = activity,
            SystemUpdateRunning = unitRunning,
            CollectedAtUtc = Now.AddMinutes(-1)
        });

        var refusal = await Assert.ThrowsAsync<ConflictException>(() => _sut.OrderAsync(serverId, "alice", Ct));

        Assert.Equal(ServerSystemUpdateErrorCodes.PackagesBusy, refusal.Code);
        Assert.Empty(await OrdersAsync(serverId));
    }

    [Fact]
    public async Task The_agent_result_of_an_on_demand_order_is_journaled_without_touching_any_schedule()
    {
        var serverId = await SeedAsync();
        var ordered = await _sut.OrderAsync(serverId, "alice", Ct);

        var recorded = await _schedules.RecordUpdateResultAsync(serverId, ordered.TaskId, new SystemUpdateResultDto
        {
            Outcome = SystemUpdateOutcome.Succeeded,
            UpgradedPackages = 7,
            ExitCode = 0,
            RebootRequired = true
        }, Ct);

        Assert.True(recorded);
        await _audit.Received(1).LogAsync("ServerSystemUpdateReported", ServerRebootScheduleService.AuditEntity, serverId,
            Arg.Is<string>(d => d.StartsWith("on demand, ", StringComparison.Ordinal) && d.Contains("7 package(s)", StringComparison.Ordinal)
                && d.Contains("reboot required: True", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        Assert.False(await _db.ServerRebootSchedules.AnyAsync(Ct));
    }

    [Fact]
    public async Task Another_servers_agent_cannot_report_an_on_demand_order()
    {
        var serverId = await SeedAsync();
        var otherId = await SeedAsync();
        var ordered = await _sut.OrderAsync(serverId, "alice", Ct);

        var recorded = await _schedules.RecordUpdateResultAsync(otherId, ordered.TaskId,
            new SystemUpdateResultDto { Outcome = SystemUpdateOutcome.Succeeded }, Ct);

        Assert.False(recorded);
    }

    [Fact]
    public async Task A_task_without_the_marker_and_without_a_schedule_is_still_refused()
    {
        var serverId = await SeedAsync();
        await SeedTaskAsync(serverId, OperationKind.SystemUpdateBeforeReboot, TaskExecutionStatus.Running, "admin task");
        var taskId = (await OrdersAsync(serverId)).Single().Id;

        var recorded = await _schedules.RecordUpdateResultAsync(serverId, taskId,
            new SystemUpdateResultDto { Outcome = SystemUpdateOutcome.Succeeded }, Ct);

        Assert.False(recorded);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("not json", false)]
    [InlineData("{}", false)]
    [InlineData("{\"AETHEUS_SYSTEM_UPDATE_ON_DEMAND\":\"0\"}", false)]
    [InlineData("{\"AETHEUS_SYSTEM_UPDATE_ON_DEMAND\":\"1\"}", true)]
    public void The_on_demand_marker_is_read_from_the_task_environment(string? json, bool expected) =>
        Assert.Equal(expected, ServerRebootScheduleService.IsOnDemand(json));

    /// <summary>Two orders at once (double click, two tabs), each on its own request scope: the first one is held right
    /// after its checks (its clock read, just before the insert); the second must wait for it, then see its open task and
    /// be refused as busy. Without the gate the second one passes the same checks and a second task is inserted.</summary>
    [Fact]
    public async Task Two_orders_at_once_give_one_task_and_one_busy_refusal()
    {
        var serverId = await SeedAsync();
        using var held = new HeldClock(Now);
        await using var firstScope = new AppDbContext(_options);
        await using var secondScope = new AppDbContext(_options);
        var first = new ServerSystemUpdateRequestService(new ServerRebootRepository(firstScope), _tasks, _audit, held,
            new RecordingLogger<ServerSystemUpdateRequestService>());
        var second = new ServerSystemUpdateRequestService(new ServerRebootRepository(secondScope), _tasks, _audit, _clock,
            new RecordingLogger<ServerSystemUpdateRequestService>());

        var firstOrder = Task.Run(() => first.OrderAsync(serverId, "alice", Ct), Ct);
        Assert.True(held.Reached.Wait(TimeSpan.FromSeconds(10), Ct), "the first order never reached its clock read");
        var secondOrder = Task.Run(() => second.OrderAsync(serverId, "bob", Ct), Ct);
        var finishedFirst = await Task.WhenAny(secondOrder, Task.Delay(TimeSpan.FromMilliseconds(500), Ct));
        Assert.NotSame(secondOrder, finishedFirst); // still waiting for the first one
        held.Let();

        await firstOrder;
        var refusal = await Assert.ThrowsAsync<ConflictException>(() => secondOrder);
        Assert.Equal(ServerSystemUpdateErrorCodes.ServerBusy, refusal.Code);
        Assert.Single(await OrdersAsync(serverId));
    }

    /// <summary>A clock whose first read blocks until <see cref="Let"/>: it pins an order between its checks and its insert.</summary>
    private sealed class HeldClock(DateTime now) : TimeProvider, IDisposable
    {
        private readonly ManualResetEventSlim _let = new();
        private int _reads;

        public ManualResetEventSlim Reached { get; } = new();

        public void Let() => _let.Set();

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                Reached.Set();
                _let.Wait(TimeSpan.FromSeconds(30));
            }
            return new DateTimeOffset(now);
        }

        public void Dispose()
        {
            _let.Dispose();
            Reached.Dispose();
        }
    }
}

/// <summary>
/// R15-8, BACK-003: the endpoint needs the named permission <see cref="PermissionKeys.ServerSystemUpgrade"/>, the one
/// <c>system/upgrade</c> checks; Server Write alone (a Contributor) is refused. The last two tests run the real
/// <see cref="ResourceAuthorizationService"/> over a substituted permission store: a role holding Server Write and Admin
/// but not the key is refused, the key alone gets through.
/// </summary>
public sealed class ServerSystemUpdateControllerTests
{
    private const int Org = 4;
    private const int RoleInOrg = 11;

    private readonly IServerSystemUpdateRequestService _service = Substitute.For<IServerSystemUpdateRequestService>();
    private readonly IResourceAuthorizationService _authz = Substitute.For<IResourceAuthorizationService>();

    public ServerSystemUpdateControllerTests() =>
        _service.OrderAsync(4, "alice", Arg.Any<CancellationToken>()).Returns(new ServerSystemUpdateOrderedDto { TaskId = 12 });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServerSystemUpdateController Controller(IServerSystemUpdateRequestService service, IResourceAuthorizationService authz) =>
        new(service, authz)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"))
                }
            }
        };

    [Fact]
    public async Task Without_the_system_upgrade_permission_the_order_is_forbidden_and_nothing_is_ordered()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), ResourceType.Server, 4, Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.ServerSystemUpgrade, 4, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await Controller(_service, _authz).Order(4, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceiveWithAnyArgs().OrderAsync(default, default!, Ct);
    }

    [Fact]
    public async Task With_the_system_upgrade_permission_the_order_is_given_in_the_callers_name()
    {
        _authz.HasPermissionAsync(Arg.Any<ClaimsPrincipal>(), PermissionKeys.ServerSystemUpgrade, 4, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await Controller(_service, _authz).Order(4, Ct);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(12, Assert.IsType<ServerSystemUpdateOrderedDto>(ok.Value).TaskId);
    }

    private (ResourceAuthorizationService Authz, IPermissionRepository Store) RealAuthorization(bool holdsKey)
    {
        var store = Substitute.For<IPermissionRepository>();
        store.GetRoleIdsForUserAsync("alice", Arg.Any<CancellationToken>()).Returns([]);
        store.GetOrganizationRoleGrantsAsync("alice", Arg.Any<CancellationToken>())
            .Returns([new OrganizationRoleGrant(Org, RoleInOrg, RoleNames.Contributor)]);
        store.GetResourceOrganizationIdAsync(ResourceType.Server, 4, Arg.Any<CancellationToken>()).Returns(Org);
        // The role holds every level on the server: Read, Write, even Admin.
        store.HasPermissionAsync(Arg.Any<List<int>>(), ResourceType.Server, Arg.Any<int?>(), Arg.Any<Permission>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.HasPermissionKeyAsync(Arg.Is<List<int>>(ids => ids.SequenceEqual(new[] { RoleInOrg })), PermissionKeys.ServerSystemUpgrade,
                4, Arg.Any<CancellationToken>())
            .Returns(holdsKey);
        return (new ResourceAuthorizationService(store, new MemoryCache(new MemoryCacheOptions()), new AuthzCacheEvictor(), new OrganizationSelection()), store);
    }

    [Fact]
    public async Task A_writer_without_the_key_is_refused_by_the_real_authorization()
    {
        var (authz, _) = RealAuthorization(holdsKey: false);
        Assert.True(await authz.HasPermissionAsync(Controller(_service, authz).User, ResourceType.Server, 4, Permission.Write, Ct));

        var result = await Controller(_service, authz).Order(4, Ct);

        Assert.IsType<ForbidResult>(result.Result);
        await _service.DidNotReceiveWithAnyArgs().OrderAsync(default, default!, Ct);
    }

    [Fact]
    public async Task A_holder_of_the_key_is_let_through_by_the_real_authorization()
    {
        var (authz, store) = RealAuthorization(holdsKey: true);

        var result = await Controller(_service, authz).Order(4, Ct);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(12, Assert.IsType<ServerSystemUpdateOrderedDto>(ok.Value).TaskId);
        await store.Received().HasPermissionKeyAsync(Arg.Any<List<int>>(), PermissionKeys.ServerSystemUpgrade, 4, Arg.Any<CancellationToken>());
    }
}
