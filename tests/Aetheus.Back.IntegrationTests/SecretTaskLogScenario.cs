// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aetheus.Back.IntegrationTests;

/// <summary>
/// A task whose stored log holds a secret, and every way a signed-in user can try to read it: the task's
/// log, one page of it, the live stream, the server-wide log list (its message filter included) and the
/// server's task list. Shared by the container and the TeamSpeak secret tests.
/// </summary>
internal static class SecretTaskLogScenario
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A finished task and its only log line, written straight to the database as a former version left them.</summary>
    public static async Task<int> SeedAsync(IServiceProvider services, int serverId, OperationKind operation, string name, string command, string line)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = new ServerTask
        {
            ServerId = serverId,
            Name = name,
            Command = command,
            Operation = operation,
            Executor = operation == OperationKind.None ? ExecutorType.Shell : ExecutorType.Operation,
            Status = TaskExecutionStatus.Success,
            CreatedAt = DateTime.UtcNow,
            Logs = [new TaskLog { Message = line, Level = TaskLogLevel.Info, Timestamp = DateTime.UtcNow }]
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync(Ct);
        return task.Id;
    }

    public static async Task AssertReadableAsync(
        AetheusWebApplicationFactory factory, HttpClient client, int serverId, int taskId, string secret, bool readable, string who)
    {
        var expected = readable ? HttpStatusCode.OK : HttpStatusCode.Forbidden;
        foreach (var route in new[] { $"/api/logs/task/{taskId}", $"/api/logs/task/{taskId}/page" })
        {
            var response = await client.GetAsync(route, Ct);
            Assert.True(expected == response.StatusCode, $"{who} on {route}: {response.StatusCode}");
            Assert.Equal(readable, (await response.Content.ReadAsStringAsync(Ct)).Contains(secret, StringComparison.Ordinal));
        }

        await using var hub = new HubConnectionBuilder()
            .WithUrl($"{factory.Server.BaseAddress}hubs/logs", options =>
            {
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.AccessTokenProvider = () => Task.FromResult(client.DefaultRequestHeaders.Authorization?.Parameter);
            })
            .Build();
        await hub.StartAsync(Ct);
        if (readable) await hub.InvokeAsync("JoinTaskGroup", taskId, Ct);
        else
        {
            var refusal = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("JoinTaskGroup", taskId, Ct));
            Assert.Contains("Access denied.", refusal.Message, StringComparison.Ordinal);
        }

        Assert.Equal(readable, await ServerLogHoldsAsync(client, serverId, secret));
    }

    /// <summary>Whether the server-wide log list gives a line holding <paramref name="secret"/>, or tells through its
    /// message filter and its count that such a line exists.</summary>
    public static async Task<bool> ServerLogHoldsAsync(HttpClient client, int serverId, string secret)
    {
        var all = await client.GetAsync($"/api/servers/{serverId}/logs?page=1&pageSize=100", Ct);
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        var listed = (await all.Content.ReadAsStringAsync(Ct)).Contains(secret, StringComparison.Ordinal);
        var filtered = await client.GetFromJsonAsync<PaginatedResult<TaskLogDto>>(
            $"/api/servers/{serverId}/logs?page=1&pageSize=1&Filters[0].Field=message&Filters[0].Operator=Contains&Filters[0].Value={Uri.EscapeDataString(secret)}",
            IntegrationJsonOptions.Default, Ct);
        Assert.Equal(listed, filtered!.TotalCount > 0);
        return listed;
    }

    public static async Task<HttpClient> LoginAsync(AetheusWebApplicationFactory factory, string role, int organizationId)
    {
        var user = await RbacAuditSeed.CreateUserAsync(factory.Services, "tasklog", (role, organizationId));
        return await IntegrationUsers.LoginClientAsync(factory, user.Username);
    }
}
