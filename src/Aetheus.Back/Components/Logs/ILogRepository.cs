// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Logs;

public interface ILogRepository
{
    Task<List<TaskLog>> GetTaskLogsAsync(int taskId, int? maxLines = null, CancellationToken ct = default);
    /// <summary>One page of a task's log from its first line, in log order, with the task's line count.</summary>
    Task<(List<TaskLog> Items, int Total)> GetTaskLogPageAsync(int taskId, int page, int pageSize, CancellationToken ct = default);
    Task<List<string>> GetTaskOutputVariableLinesAsync(int taskId, CancellationToken ct = default);
    /// <summary>The run, server and project of a task, with the organizations the live log pushes are scoped to; null
    /// when the task does not exist.</summary>
    Task<TaskLogScope?> GetTaskLogScopeAsync(int taskId, CancellationToken ct = default);
    /// <summary>The project of a run and its organization; null for a run whose pipeline belongs to no project.</summary>
    Task<RunProject?> GetRunProjectAsync(int pipelineRunId, CancellationToken ct = default);
    Task<TaskLog> AddLogAsync(TaskLog log, CancellationToken ct = default);
    Task AddLogsAsync(List<TaskLog> logs, CancellationToken ct = default);
    Task<int> DeleteLogsOlderThanAsync(DateTime cutoff, CancellationToken ct = default);
}

/// <summary>O-20: where a task's log lines belong: its run (for secret masking), its server and, for a pipeline task of
/// a project, the project, each with its organization so the pushes reach only the readers of that resource.
/// <paramref name="MasksTeamspeakSecrets"/>: the lines come from TeamSpeak and their secret values are masked (A1206-3).</summary>
public sealed record TaskLogScope(
    int? PipelineRunId, int ServerId, int ServerOrganizationId, int? ProjectId, int? ProjectOrganizationId,
    bool MasksTeamspeakSecrets = false);

/// <summary>The project of a run and its organization.</summary>
public sealed record RunProject(int ProjectId, int OrganizationId);
