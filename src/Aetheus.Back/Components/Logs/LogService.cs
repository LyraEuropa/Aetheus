// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;
using Aetheus.Back.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Aetheus.Back.Components.Logs;

public class LogService(
    ILogRepository repo,
    IHubContext<LogHub> logHub,
    ISecretMaskingService secretMasking,
    IEncryptionService encryption,
    IEntityChangeNotifier changes) : ILogService
{
    public async Task<List<TaskLogDto>> GetTaskLogsAsync(int taskId, int? maxLines = null, CancellationToken ct = default)
    {
        var boundedMaxLines = maxLines.HasValue ? Math.Clamp(maxLines.Value, 1, 20000) : (int?)null;
        var logs = await repo.GetTaskLogsAsync(taskId, boundedMaxLines, ct).ConfigureAwait(false);
        return MapLogs(logs, await ReadableMessageAsync(taskId, ct).ConfigureAwait(false));
    }

    public async Task<PaginatedResult<TaskLogDto>> GetTaskLogPageAsync(int taskId, int page, int pageSize, CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        var (items, total) = await repo.GetTaskLogPageAsync(taskId, page, pageSize, ct).ConfigureAwait(false);
        return new PaginatedResult<TaskLogDto>
        {
            Items = MapLogs(items, await ReadableMessageAsync(taskId, ct).ConfigureAwait(false)),
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        };
    }

    public Task<List<string>> GetTaskOutputVariableLinesAsync(int taskId, CancellationToken ct = default) =>
        repo.GetTaskOutputVariableLinesAsync(taskId, ct);

    public async Task<List<TaskLogDto>> GetTaskLogsUnmaskedAsync(int taskId, int? maxLines = null, CancellationToken ct = default)
    {
        var boundedMaxLines = maxLines.HasValue ? Math.Clamp(maxLines.Value, 1, 20000) : (int?)null;
        var logs = await repo.GetTaskLogsAsync(taskId, boundedMaxLines, ct).ConfigureAwait(false);
        return MapLogs(logs, log => string.IsNullOrEmpty(log.OriginalMessage)
            ? log.Message
            : encryption.DecryptValue(log.OriginalMessage));
    }

    // A TeamSpeak line stored before it was masked on receipt is masked as it is read.
    private async Task<Func<TaskLog, string>> ReadableMessageAsync(int taskId, CancellationToken ct) =>
        await repo.GetTaskLogScopeAsync(taskId, ct).ConfigureAwait(false) is { MasksTeamspeakSecrets: true }
            ? static log => TeamspeakSecretText.Mask(log.Message)
            : static log => log.Message;

    private async Task<string> MaskAsync(string message, TaskLogScope? scope, CancellationToken ct)
    {
        var masked = await secretMasking.MaskAsync(message, scope?.PipelineRunId, ct).ConfigureAwait(false);
        return scope is { MasksTeamspeakSecrets: true } ? TeamspeakSecretText.Mask(masked) : masked;
    }

    private static List<TaskLogDto> MapLogs(
        IEnumerable<TaskLog> logs,
        Func<TaskLog, string> getMessage) =>
        logs.Select(log => new TaskLogDto
        {
            Id = log.Id,
            TaskId = log.TaskId,
            Level = log.Level,
            Message = getMessage(log),
            Timestamp = log.Timestamp
        }).ToList();

    public async Task AppendLogAsync(AppendLogRequest request, CancellationToken ct = default)
    {
        var scope = await repo.GetTaskLogScopeAsync(request.TaskId, ct).ConfigureAwait(false);
        var maskedMessage = await MaskAsync(request.Message, scope, ct).ConfigureAwait(false);
        var hasMasking = !string.Equals(request.Message, maskedMessage, StringComparison.Ordinal);

        var log = new TaskLog
        {
            TaskId = request.TaskId,
            Level = request.Level,
            Message = maskedMessage,
            // F-16: store the unmasked original encrypted at rest.
            OriginalMessage = hasMasking ? encryption.EncryptValue(request.Message) : null
        };
        await repo.AddLogAsync(log, ct).ConfigureAwait(false);

        await logHub.Clients.Group($"task-{request.TaskId}").SendAsync("LogReceived", new TaskLogDto
        {
            Id = log.Id,
            TaskId = log.TaskId,
            Level = log.Level,
            Message = maskedMessage,
            Timestamp = log.Timestamp
        }, ct).ConfigureAwait(false);
        if (scope is not null) await AnnounceAsync([scope], ct).ConfigureAwait(false);
    }

    public async Task AppendLogsAsync(List<AppendLogRequest> requests, CancellationToken ct = default)
    {
        if (requests.Count == 0) return;

        // Resolve pipeline run IDs and mask messages
        var taskScopes = new Dictionary<int, TaskLogScope?>();
        var maskedLogs = new List<TaskLog>(requests.Count);

        foreach (var request in requests)
        {
            if (!taskScopes.TryGetValue(request.TaskId, out var scope))
            {
                scope = await repo.GetTaskLogScopeAsync(request.TaskId, ct).ConfigureAwait(false);
                taskScopes[request.TaskId] = scope;
            }

            var maskedMessage = await MaskAsync(request.Message, scope, ct).ConfigureAwait(false);
            var hasMasking = !string.Equals(request.Message, maskedMessage, StringComparison.Ordinal);
            maskedLogs.Add(new TaskLog
            {
                TaskId = request.TaskId,
                Level = request.Level,
                Message = maskedMessage,
                // F-16: store the unmasked original encrypted at rest.
                OriginalMessage = hasMasking ? encryption.EncryptValue(request.Message) : null
            });
        }

        await repo.AddLogsAsync(maskedLogs, ct).ConfigureAwait(false);

        // F20: Group by TaskId and broadcast a single batched message per group
        // instead of one SignalR send per log line.
        foreach (var group in maskedLogs.GroupBy(l => l.TaskId))
        {
            var dtos = group.Select(log => new TaskLogDto
            {
                // FRONT-010: the persisted id travels with the line, so the run page can tell a streamed
                // line from the same line read again in a snapshot or a page of the full log.
                Id = log.Id,
                TaskId = log.TaskId,
                Level = log.Level,
                Message = log.Message,
                Timestamp = log.Timestamp
            }).ToList();

            await logHub.Clients.Group($"task-{group.Key}").SendAsync("LogsReceived", dtos, ct).ConfigureAwait(false);
        }

        await AnnounceAsync([.. taskScopes.Values.OfType<TaskLogScope>()], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// O-20: the server logs page and the project logs page list the lines of many tasks, so they cannot join each
    /// task's group. Each server, and each project of a pipeline task, whose lines were just stored is told once per
    /// batch on the scoped EntityHub feed (only the connections allowed to read that server or project are in its
    /// groups); the payload is the id alone, the page reads its current block again.
    /// </summary>
    private async Task AnnounceAsync(IReadOnlyCollection<TaskLogScope> scopes, CancellationToken ct)
    {
        foreach (var server in scopes.DistinctBy(scope => scope.ServerId))
            await changes.BroadcastOperationalAsync(ResourceType.Server, server.ServerId,
                OperationalRealtimeEvents.ServerLogsChanged, ct, server.ServerOrganizationId).ConfigureAwait(false);
        foreach (var project in scopes.Where(scope => scope.ProjectId is not null).DistinctBy(scope => scope.ProjectId))
            await changes.BroadcastOperationalAsync(ResourceType.Project, project.ProjectId!.Value,
                OperationalRealtimeEvents.ProjectLogsChanged, ct, project.ProjectOrganizationId).ConfigureAwait(false);
    }
}
