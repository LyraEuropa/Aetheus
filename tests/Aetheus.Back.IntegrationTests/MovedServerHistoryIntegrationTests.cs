// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Aetheus.Back.IntegrationTests.ServerMoveIntegrationTests;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// ORG25-3: the organization a server left reads what the server did for it before the move, and nothing else: nothing
/// recorded after the move, and no action. The organization it went to reads nothing of that history. Real HTTP and hub
/// connections on real PostgreSQL, one administrator and one reader of each organization.
/// </summary>
public sealed class MovedServerHistoryIntegrationTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>
{
    private const string OldLine = "zz line of the former organization";
    private const string NewLine = "zz line of the new organization";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheFormerOrganization_ReadsItsHistory_AndNothingRecordedAfterTheMove()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        foreach (var role in new[] { RoleNames.OrganizationAdmin, RoleNames.Reader })
        {
            using var client = await ClientAsync(factory, role, moved.Former.OrganizationId);

            var row = Assert.Single(await RetiredAsync(client));
            Assert.Equal((moved.TraceId, true), (row.Id, row.MovedAway));
            Assert.Equal([moved.OldTaskId, moved.OldRunTaskId], (await TasksAsync(client, $"&serverId={moved.TraceId}")).Select(task => task.Id).Order());
            Assert.All(await TasksAsync(client), task => Assert.NotEqual(moved.NewTaskId, task.Id));
            Assert.Contains("history", (await client.GetFromJsonAsync<TaskFilterValuesDto>("/api/tasks/filter-values", IntegrationJsonOptions.Default, Ct))!.ServerNames);
            foreach (var taskId in new[] { moved.OldTaskId, moved.OldRunTaskId })
            {
                var task = (await client.GetFromJsonAsync<ServerTaskDto>($"/api/tasks/{taskId}", IntegrationJsonOptions.Default, Ct))!;
                Assert.Equal((moved.TraceId, "history"), (task.ServerId, task.ServerName));
                Assert.Contains(OldLine, await client.GetStringAsync($"/api/logs/task/{taskId}", Ct), StringComparison.Ordinal);
                Assert.Contains(OldLine, await client.GetStringAsync($"/api/logs/task/{taskId}/page", Ct), StringComparison.Ordinal);
            }
            Assert.Contains(moved.OldRunTaskId, (await client.GetFromJsonAsync<PaginatedResult<ServerTaskDto>>(
                $"/api/projects/{moved.Former.ProjectId}/tasks?page=1&pageSize=50", IntegrationJsonOptions.Default, Ct))!.Items.Select(task => task.Id));

            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/tasks/{moved.NewTaskId}"));
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/logs/task/{moved.NewTaskId}"));
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/logs/task/{moved.NewTaskId}/page"));
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/servers/{moved.ServerId}"));
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/servers/{moved.ServerId}/pipelines"));
        }
    }

    [Fact]
    public async Task TheFormerOrganization_CanDoNothing_WithTheServerNorWithItsHistory()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        using var client = await ClientAsync(factory, RoleNames.OrganizationAdmin, moved.Former.OrganizationId);

        foreach (var serverId in new[] { moved.ServerId, moved.TraceId })
        {
            foreach (var send in new Func<Task<HttpResponseMessage>>[]
            {
                () => client.PostAsJsonAsync("/api/tasks", new CreateTaskRequest { ServerId = serverId, Name = "zz", Command = "true" }, IntegrationJsonOptions.Default, Ct),
                () => client.PostAsJsonAsync("/api/tasks/operation",
                    new CreateOperationRequest { ServerId = serverId, Name = "zz", Operation = OperationKind.ServiceRestart, Target = "nginx" }, IntegrationJsonOptions.Default, Ct),
                () => client.PostAsJsonAsync($"/api/servers/{serverId}/services/action", new ServiceActionRequest { Action = ServiceAction.Restart, ServiceName = "nginx" }, IntegrationJsonOptions.Default, Ct),
                () => client.PostAsJsonAsync($"/api/servers/{serverId}/pipeline-runner", new UpdatePipelineRunnerRequest { Enabled = true }, IntegrationJsonOptions.Default, Ct),
                () => client.DeleteAsync($"/api/servers/{serverId}", Ct),
                () => client.DeleteAsync($"/api/servers/{serverId}/permanent", Ct)
            })
            {
                using var response = await send();
                Assert.True(response.StatusCode == HttpStatusCode.Forbidden,
                    $"{response.RequestMessage!.Method} {response.RequestMessage.RequestUri!.AbsolutePath} on {serverId}: {(int)response.StatusCode}");
            }
        }
        using (var cancel = await client.PostAsync($"/api/tasks/{moved.OldTaskId}/cancel", null, Ct))
            Assert.Equal(HttpStatusCode.Forbidden, cancel.StatusCode);
        // The history opens no other page of the server: only its tasks and their logs.
        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/servers/{moved.TraceId}"));
    }

    [Fact]
    public async Task TheNewOrganization_ReadsNothingOfTheFormerHistory()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        using var client = await ClientAsync(factory, RoleNames.OrganizationAdmin, moved.Next.OrganizationId);

        Assert.Empty(await RetiredAsync(client));
        Assert.Equal([moved.NewTaskId], (await TasksAsync(client)).Select(task => task.Id));
        Assert.Empty(await TasksAsync(client, $"&serverId={moved.TraceId}"));
        foreach (var taskId in new[] { moved.OldTaskId, moved.OldRunTaskId })
        {
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/tasks/{taskId}"));
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/logs/task/{taskId}"));
            Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(client, $"/api/logs/task/{taskId}/page"));
        }
        Assert.Contains(NewLine, await client.GetStringAsync($"/api/logs/task/{moved.NewTaskId}", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASiteAdministrator_ReadsBothSides()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using var admin = await IntegrationUsers.AdminClientAsync(factory);

        foreach (var taskId in new[] { moved.OldTaskId, moved.OldRunTaskId, moved.NewTaskId })
        {
            Assert.Equal(HttpStatusCode.OK, await GetAsync(admin, $"/api/tasks/{taskId}"));
            Assert.Equal(HttpStatusCode.OK, await GetAsync(admin, $"/api/logs/task/{taskId}"));
        }
        var listed = (await TasksAsync(admin)).Select(task => task.Id).ToList();
        Assert.All(new[] { moved.OldTaskId, moved.OldRunTaskId, moved.NewTaskId }, id => Assert.Contains(id, listed));
    }

    [Fact]
    public async Task ALogThatCanHoldASecret_KeepsItsOwnRule_AfterTheMove()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Tasks.Where(task => task.Id == moved.OldTaskId)
                .ExecuteUpdateAsync(set => set.SetProperty(task => task.Command, "docker inspect zz"), Ct);

        using var administrator = await ClientAsync(factory, RoleNames.OrganizationAdmin, moved.Former.OrganizationId);
        using var reader = await ClientAsync(factory, RoleNames.Reader, moved.Former.OrganizationId);

        Assert.Equal(HttpStatusCode.OK, await GetAsync(administrator, $"/api/logs/task/{moved.OldTaskId}"));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(reader, $"/api/tasks/{moved.OldTaskId}"));
        Assert.Equal(HttpStatusCode.Forbidden, await GetAsync(reader, $"/api/logs/task/{moved.OldTaskId}"));
    }

    [Fact]
    public async Task ATeamspeakSecretStoredBeforeTheMasking_StaysMasked_AfterTheMove()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Tasks.Where(task => task.Id == moved.OldTaskId).ExecuteUpdateAsync(set => set
                .SetProperty(task => task.Operation, OperationKind.TeamspeakServerQuery).SetProperty(task => task.Command, "serverinfo"), Ct);
            await db.TaskLogs.Where(log => log.TaskId == moved.OldTaskId)
                .ExecuteUpdateAsync(set => set.SetProperty(log => log.Message, "virtualserver_password=zzhunter2"), Ct);
        }

        using var client = await ClientAsync(factory, RoleNames.OrganizationAdmin, moved.Former.OrganizationId);

        Assert.DoesNotContain("zzhunter2", await client.GetStringAsync($"/api/logs/task/{moved.OldTaskId}", Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLogStream_FollowsTheSameRule()
    {
        await using var factory = new AetheusWebApplicationFactory(fixture.ConnectionString);
        var moved = await MoveWithHistoryAsync(factory);
        using var quiet = factory.QuietConsoleForProvokedRefusals();
        await using var former = await LogHubAsync(factory, moved.Former.OrganizationId);
        await using var next = await LogHubAsync(factory, moved.Next.OrganizationId);

        await former.InvokeAsync("JoinTaskGroup", moved.OldTaskId, Ct);
        await next.InvokeAsync("JoinTaskGroup", moved.NewTaskId, Ct);
        await Assert.ThrowsAsync<HubException>(() => former.InvokeAsync("JoinTaskGroup", moved.NewTaskId, Ct));
        await Assert.ThrowsAsync<HubException>(() => next.InvokeAsync("JoinTaskGroup", moved.OldTaskId, Ct));
    }

    private sealed record Moved(
        RbacAuditSeed.Tenant Former, RbacAuditSeed.Tenant Next, int ServerId, int TraceId, int OldTaskId, int OldRunTaskId, int NewTaskId);

    /// <summary>A server with a task of its own and the step of a run, moved over HTTP, that then works for the other
    /// organization.</summary>
    private static async Task<Moved> MoveWithHistoryAsync(AetheusWebApplicationFactory factory)
    {
        var (former, next) = await TwoOrganizationsAsync(factory);
        var (serverId, _) = await InstallAsync(factory, former.OrganizationId, $"h{Guid.NewGuid():N}"[..12]);
        await SetSettingsAsync(factory, serverId, "history", []);
        int oldTaskId, oldRunTaskId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = new PipelineRun { PipelineId = former.PipelineId, Status = PipelineStatus.Success, StartedAt = DateTime.UtcNow, CompletedAt = DateTime.UtcNow };
            db.Add(run);
            await db.SaveChangesAsync(Ct);
            oldTaskId = await AddTaskAsync(db, serverId, OldLine, null);
            oldRunTaskId = await AddTaskAsync(db, serverId, OldLine, run.Id);
            db.Add(new PipelineStepRun { PipelineRunId = run.Id, StageName = "Build", StepName = "Say", ServerId = serverId, TaskId = oldRunTaskId, Status = TaskExecutionStatus.Success });
            await db.SaveChangesAsync(Ct);
        }
        using var admin = await IntegrationUsers.AdminClientAsync(factory);
        using (var response = await MoveAsync(admin, serverId, next.OrganizationId))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var traceId = await db.Servers.IgnoreQueryFilters([ServerQueryFilters.ExcludeRetired])
                .Where(row => row.MovedAway && row.OrganizationId == former.OrganizationId).Select(row => row.Id).SingleAsync(Ct);
            return new Moved(former, next, serverId, traceId, oldTaskId, oldRunTaskId, await AddTaskAsync(db, serverId, NewLine, null));
        }
    }

    private static async Task<int> AddTaskAsync(AppDbContext db, int serverId, string line, int? runId)
    {
        var task = new ServerTask { ServerId = serverId, Name = "zz step", Command = "true", Status = TaskExecutionStatus.Success, PipelineRunId = runId };
        task.Logs.Add(new TaskLog { Message = line, Timestamp = DateTime.UtcNow });
        db.Add(task);
        await db.SaveChangesAsync(Ct);
        return task.Id;
    }

    private static async Task<HttpClient> ClientAsync(AetheusWebApplicationFactory factory, string role, int organizationId) =>
        await IntegrationUsers.LoginClientAsync(factory, (await RbacAuditSeed.CreateUserAsync(factory.Services, "history", (role, organizationId))).Username);

    private static async Task<HttpStatusCode> GetAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url, Ct);
        return response.StatusCode;
    }

    private static async Task<List<RetiredServerDto>> RetiredAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<PaginatedResult<RetiredServerDto>>("/api/servers/retired?page=1&pageSize=50", IntegrationJsonOptions.Default, Ct))!.Items;

    private static async Task<List<ServerTaskDto>> TasksAsync(HttpClient client, string scope = "")
    {
        var page = (await client.GetFromJsonAsync<PaginatedResult<ServerTaskDto>>($"/api/tasks?page=1&pageSize=100{scope}", IntegrationJsonOptions.Default, Ct))!;
        Assert.Equal(page.TotalCount, page.Items.Count);
        return page.Items;
    }

    private static async Task<HubConnection> LogHubAsync(AetheusWebApplicationFactory factory, int organizationId)
    {
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "stream", (RoleNames.OrganizationAdmin, organizationId));
        using var client = factory.CreateClient();
        var token = await IntegrationUsers.LoginTokenAsync(factory, client, user.Username);
        var hub = new HubConnectionBuilder()
            .WithUrl($"{factory.Server.BaseAddress}hubs/logs", options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        await hub.StartAsync(Ct);
        return hub;
    }
}
