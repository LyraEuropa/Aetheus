// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Aetheus.Back.Data;
using Aetheus.Back.Data.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aetheus.Back.Tests;

public class LogsControllerIntegrationTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AgentSessionId = "11111111111111111111111111111111";
    private const long AgentSessionFencingToken = 1;
    private readonly string _agentToken = $"test-agent-token-{Guid.NewGuid():N}";
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public LogsControllerIntegrationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CustomWebApplicationFactory.GenerateTestToken());
    }

    private HttpClient CreateAgentClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", _agentToken);
        return client;
    }

    // ──── GetTaskLogs ────

    [Fact]
    public async Task GetTaskLogs_ExistingTask_ReturnsLogs()
    {
        var (_, taskId) = await SeedServerAndTaskAsync();
        await SeedLogsAsync(taskId);

        var response = await _client.GetAsync($"/api/logs/task/{taskId}", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var logs = await response.Content.ReadFromJsonAsync<List<TaskLogDto>>(TestJsonOptions.Default, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(logs);
        Assert.NotEmpty(logs);
    }

    [Fact]
    public async Task GetTaskLogs_NoLogs_ReturnsEmptyList()
    {
        var (_, taskId) = await SeedServerAndTaskAsync();

        var logs = await _client.GetFromJsonAsync<List<TaskLogDto>>($"/api/logs/task/{taskId}", TestJsonOptions.Default, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(logs);
        Assert.Empty(logs);
    }

    // ──── GetTaskLogPage ────

    [Fact]
    public async Task GetTaskLogPage_PagesTheCompleteLogFromItsFirstLine_InLogOrder()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, taskId) = await SeedServerAndTaskAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // One batch: the context stamps every line with the same Timestamp, so only the id keeps their
            // order from one page to the next.
            db.TaskLogs.AddRange(Enumerable.Range(0, 450).Select(i => new TaskLog
            {
                TaskId = taskId,
                Level = TaskLogLevel.Info,
                Message = $"line {i:D3}"
            }));
            await db.SaveChangesAsync(ct);
        }

        var pages = new List<PaginatedResult<TaskLogDto>>();
        for (var page = 1; page <= 3; page++)
            pages.Add((await _client.GetFromJsonAsync<PaginatedResult<TaskLogDto>>(
                $"/api/logs/task/{taskId}/page?page={page}&pageSize=200", TestJsonOptions.Default, ct))!);

        Assert.All(pages, page => Assert.Equal(450, page.TotalCount));
        Assert.Equal([200, 200, 50], pages.Select(page => page.Items.Count));
        Assert.Equal(Enumerable.Range(0, 450).Select(i => $"line {i:D3}"),
            pages.SelectMany(page => page.Items).Select(line => line.Message));
        // Ask for more and the page stays at 200 lines (pagination is clamped like every list).
        var oversized = await _client.GetFromJsonAsync<PaginatedResult<TaskLogDto>>(
            $"/api/logs/task/{taskId}/page?page=1&pageSize=5000", TestJsonOptions.Default, ct);
        Assert.Equal(200, oversized!.Items.Count);
    }

    [Fact]
    public async Task GetTaskLogPage_UnknownTask_Returns404()
    {
        var response = await _client.GetAsync("/api/logs/task/987654/page?page=1&pageSize=200",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ──── AppendLog (Agent) ────

    [Fact]
    public async Task AppendLog_ValidRequest_Returns200()
    {
        var (_, taskId) = await SeedServerAndTaskAsync();
        var agentClient = CreateAgentClient();

        var response = await agentClient.PostAsJsonAsync("/api/logs", new AppendLogRequest
        {
            TaskId = taskId,
            AgentSessionId = AgentSessionId,
            AgentSessionFencingToken = AgentSessionFencingToken,
            Level = TaskLogLevel.Info,
            Message = "Build started"
        }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AppendLog_ThenGetLogs_ReturnsAppended()
    {
        var (_, taskId) = await SeedServerAndTaskAsync();
        var agentClient = CreateAgentClient();

        await agentClient.PostAsJsonAsync("/api/logs", new AppendLogRequest
        {
            TaskId = taskId,
            AgentSessionId = AgentSessionId,
            AgentSessionFencingToken = AgentSessionFencingToken,
            Level = TaskLogLevel.Info,
            Message = "Step 1 complete"
        }, cancellationToken: TestContext.Current.CancellationToken);

        var logs = await _client.GetFromJsonAsync<List<TaskLogDto>>($"/api/logs/task/{taskId}", TestJsonOptions.Default, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(logs);
        Assert.Contains(logs, l => l.Message == "Step 1 complete");
    }

    // ──── AppendLogs Batch (Agent) ────

    [Fact]
    public async Task AppendLogs_BatchRequest_Returns200()
    {
        var (_, taskId) = await SeedServerAndTaskAsync();
        var agentClient = CreateAgentClient();

        var requests = new List<AppendLogRequest>
        {
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Info, Message = "Line 1" },
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Warning, Message = "Line 2" },
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Error, Message = "Line 3" }
        };

        var response = await agentClient.PostAsJsonAsync("/api/logs/batch", requests, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>O-18: 5792 bare "HTTP 400 for POST /api/logs/batch" lines on 2026-12-04, none saying why. The refusal's
    /// own line now names the invalid field and the rule it broke, without the submitted text.</summary>
    [Fact]
    public async Task O18_ABatchRefusedByValidation_LogsOneLineThatSaysWhy_WithoutTheSubmittedText()
    {
        List<(LogLevel Level, string Category, string Message)> lines = [];
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new LineCapture(lines))));
        var (_, taskId) = await SeedServerAndTaskAsync(factory.Services);
        using var agentClient = factory.CreateClient();
        agentClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _agentToken);
        var oversized = new string('z', AppendLogRequest.MaxMessageLength + 1);
        List<AppendLogRequest> requests =
        [
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Info, Message = "fine" },
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Info, Message = oversized }
        ];

        var response = await agentClient.PostAsJsonAsync("/api/logs/batch", requests, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        List<(LogLevel Level, string Category, string Message)> refusals;
        lock (lines)
            refusals = [.. lines.Where(line => line.Message.Contains("/api/logs/batch", StringComparison.Ordinal))];
        var refusal = Assert.Single(refusals);
        Assert.StartsWith("HTTP 400 for POST /api/logs/batch: validation failed: ", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("[1].Message", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("maximum length of 50000", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("zzzz", refusal.Message, StringComparison.Ordinal);
    }

    /// <summary>A model-binding failure's default message quotes the client's value ("The value 'x' is not valid for
    /// entityId."): the refusal's line names the field and says "invalid value", never the value itself.</summary>
    [Fact]
    public async Task ARefusalForAValueThatDoesNotBind_NamesTheField_WithoutTheSubmittedValue()
    {
        List<(LogLevel Level, string Category, string Message)> lines = [];
        using var factory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(new LineCapture(lines))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CustomWebApplicationFactory.GenerateTestToken());

        var response = await client.GetAsync("/api/audit?entityId=secret-value", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        List<(LogLevel Level, string Category, string Message)> refusals;
        lock (lines)
            refusals = [.. lines.Where(line => line.Message.Contains("/api/audit", StringComparison.Ordinal))];
        var refusal = Assert.Single(refusals);
        Assert.Contains("validation failed: entityId: invalid value", refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", refusal.Message, StringComparison.Ordinal);
    }

    private sealed class LineCapture(List<(LogLevel Level, string Category, string Message)> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(sink, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(List<(LogLevel Level, string Category, string Message)> sink, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (sink)
                    sink.Add((logLevel, category, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public async Task AppendLogs_Batch_ThenGetLogs_ReturnsAll()
    {
        var (_, taskId) = await SeedServerAndTaskAsync();
        var agentClient = CreateAgentClient();

        var requests = new List<AppendLogRequest>
        {
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Info, Message = "Batch A" },
            new() { TaskId = taskId, AgentSessionId = AgentSessionId, AgentSessionFencingToken = AgentSessionFencingToken, Level = TaskLogLevel.Debug, Message = "Batch B" }
        };
        await agentClient.PostAsJsonAsync("/api/logs/batch", requests, cancellationToken: TestContext.Current.CancellationToken);

        var logs = await _client.GetFromJsonAsync<List<TaskLogDto>>($"/api/logs/task/{taskId}", TestJsonOptions.Default, cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(logs);
        Assert.True(logs.Count >= 2);
    }

    // ──── Auth ────

    [Fact]
    public async Task Unauthorized_NoToken_Returns401()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/logs/task/1", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ──── Helpers ────

    private async Task<(int serverId, int taskId)> SeedServerAndTaskAsync(IServiceProvider? services = null)
    {
        using var scope = (services ?? _factory.Services).CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var serverName = $"log-test-server-{Guid.NewGuid():N}";
        var server = new Server
        {
            Name = serverName,
            Type = ServerType.Normal,
            Status = ServerStatus.Online,
            IpAddress = "10.0.0.80",
            AgentVersion = "1.0.0",
            OsDescription = "Linux",
            LastHeartbeat = DateTime.UtcNow,
            AgentSessionId = AgentSessionId,
            AgentSessionFencingToken = AgentSessionFencingToken,
            AgentSessionLeaseExpiresAt = DateTime.UtcNow.AddMinutes(5)
        };
        db.Servers.Add(server);
        await db.SaveChangesAsync();

        var hmacKey = Encoding.UTF8.GetBytes("aetheus-dev-key-minimum-32-bytes!!");
        var tokenHash = Convert.ToBase64String(HMACSHA256.HashData(
            hmacKey, Encoding.UTF8.GetBytes(_agentToken)));
        db.ServerTokens.Add(new ServerToken
        {
            ServerId = server.Id,
            TokenHash = tokenHash,
            ExpiresAt = DateTime.UtcNow.AddDays(30)
        });

        var task = new ServerTask
        {
            ServerId = server.Id,
            Name = "log-test-task",
            Command = "echo test",
            Status = TaskExecutionStatus.Running,
            TimeoutSeconds = 60,
            AssignedAgentSessionId = AgentSessionId,
            AssignedAgentSessionFencingToken = AgentSessionFencingToken
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync();

        return (server.Id, task.Id);
    }

    private async Task SeedLogsAsync(int taskId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        db.TaskLogs.AddRange(
            new TaskLog { TaskId = taskId, Level = TaskLogLevel.Info, Message = "Starting..." },
            new TaskLog { TaskId = taskId, Level = TaskLogLevel.Info, Message = "Done." });
        await db.SaveChangesAsync();
    }
}
