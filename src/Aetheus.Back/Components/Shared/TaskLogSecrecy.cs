// SPDX-License-Identifier: EUPL-1.2
using System.Linq.Expressions;
using Aetheus.Back.Data.Entities;

namespace Aetheus.Back.Components.Shared;

/// <summary>
/// The tasks whose output can hold a secret, and what reading it takes. Each rule is one expression, run in
/// memory for one task and in SQL for the server-wide list, so the two can never disagree. The logs of a
/// pipeline run are out of scope: they follow the run's own permission and are masked with its secrets.
/// </summary>
internal static class TaskLogSecrecy
{
    /// <summary>The TeamSpeak operations whose output is masked with <see cref="TeamspeakSecretText"/>.</summary>
    internal static readonly OperationKind[] TeamspeakOutputs =
        [OperationKind.TeamspeakServerQuery, OperationKind.TeamspeakGetLogs, OperationKind.TeamspeakGracefulRestart, OperationKind.TeamspeakSetup];

    /// <summary>Prints a container's environment: <c>docker inspect</c> in any form, or a resolved Compose file. The
    /// command is read as well as the name, so a task queued by hand is covered too.</summary>
    private static readonly Expression<Func<ServerTask, bool>> s_containerEnvironment = task =>
        task.PipelineRunId == null && task.Operation == OperationKind.None
        && (task.Name.StartsWith(ServerTaskNames.DockerInspectPrefix)
            || task.Name.StartsWith(ServerTaskNames.DockerEnvPrefix)
            || task.Name.StartsWith(DockerTaskNames.ComposeFilePrefix)
            || task.Command.Contains("docker inspect")
            || task.Command.Contains("docker container inspect")
            || ((task.Command.Contains("docker compose") || task.Command.Contains("docker-compose")) && task.Command.Contains(" config")));

    private static readonly Expression<Func<ServerTask, bool>> s_ordinaryQuery =
        AnyOf(TeamspeakQueryCommands.Ordinary.Select(
            command => (Expression<Func<ServerTask, bool>>)(task => task.Command.StartsWith(command))));

    private static readonly Expression<Func<ServerTask, bool>> s_unknownQuery = task =>
        task.PipelineRunId == null
        && task.Operation == OperationKind.TeamspeakServerQuery
        && !task.Command.StartsWith(TeamspeakQueryCommands.SnapshotCreate);

    private static readonly Expression<Func<ServerTask, bool>> s_administratorTask = task =>
        task.PipelineRunId == null
        && (task.Operation == OperationKind.DockerExecScript
            || task.Name.StartsWith(ServerTaskNames.DockerExecPrefix)
            || task.Name.StartsWith(TeamspeakQueryCommands.TokenTaskPrefix));

    /// <summary>The output of a command only a Server Admin may launch: a free command in a container, a TeamSpeak
    /// privilege key, or a raw ServerQuery command that is not known to be harmless.</summary>
    private static readonly Expression<Func<ServerTask, bool>> s_administratorCommand =
        AnyOf([s_administratorTask, AllOf([s_unknownQuery, Not(s_ordinaryQuery)])]);

    /// <summary>A TeamSpeak snapshot: the whole server configuration, given to whoever may take one.</summary>
    private static readonly Expression<Func<ServerTask, bool>> s_writerCommand = task =>
        task.PipelineRunId == null
        && (task.Name.StartsWith(TeamspeakQueryCommands.SnapshotTaskPrefix)
            || (task.Operation == OperationKind.TeamspeakServerQuery
                && task.Command.StartsWith(TeamspeakQueryCommands.SnapshotCreate)));

    // A line of a TeamSpeak task that still shows a secret: stored before the masking existed.
    private static readonly Expression<Func<TaskLog, bool>> s_unmaskedLine = AllOf(
    [
        log => log.OriginalMessage == null,
        AnyOf(TeamspeakSecretText.Names.Select(
            name => (Expression<Func<TaskLog, bool>>)(log => log.Message.ToLower().Contains(name))))
    ]);

    private static readonly Expression<Func<TaskLog, bool>> s_unmaskedTeamspeakLine =
        AllOf([log => TeamspeakOutputs.Contains(log.Task.Operation), s_unmaskedLine]);

    private static readonly Func<ServerTask, bool> s_isContainerEnvironment = s_containerEnvironment.Compile();
    private static readonly Func<ServerTask, bool> s_isAdministratorCommand = s_administratorCommand.Compile();
    private static readonly Func<ServerTask, bool> s_isWriterCommand = s_writerCommand.Compile();

    internal static bool IsRestricted(ServerTask task) =>
        s_isContainerEnvironment(task) || s_isAdministratorCommand(task) || s_isWriterCommand(task);

    internal static bool Allows(ServerTask task, TaskLogReader reader) =>
        (reader.SeesContainerEnvironment || !s_isContainerEnvironment(task))
        && (reader.CanAdmin || !s_isAdministratorCommand(task))
        && (reader.CanWrite || !s_isWriterCommand(task));

    /// <summary>The log lines of <paramref name="tasks"/> that <paramref name="reader"/> may read. A TeamSpeak line stored
    /// before the masking existed is left out for everybody but an administrator, so a filter on the message cannot
    /// tell that it is there either.</summary>
    internal static IQueryable<TaskLog> ReadableLogs(IQueryable<ServerTask> tasks, TaskLogReader reader)
    {
        var logs = ReadableTasks(tasks, reader).SelectMany(task => task.Logs);
        return reader.CanAdmin ? logs : logs.Where(Not(s_unmaskedTeamspeakLine));
    }

    /// <summary>Those of <paramref name="logs"/> that <see cref="ReadableLogs"/> leaves out when their task is one of
    /// <see cref="TeamspeakOutputs"/>: to count them, never to show them.</summary>
    internal static IQueryable<TaskLog> UnmaskedLines(IQueryable<TaskLog> logs) => logs.Where(s_unmaskedLine);

    /// <summary>The tasks whose log <paramref name="reader"/> may open. The lines of a TeamSpeak task still need
    /// <see cref="ReadableLogs"/> before they are shown.</summary>
    internal static IQueryable<ServerTask> ReadableTasks(IQueryable<ServerTask> tasks, TaskLogReader reader)
    {
        if (!reader.SeesContainerEnvironment) tasks = tasks.Where(Not(s_containerEnvironment));
        if (!reader.CanAdmin) tasks = tasks.Where(Not(s_administratorCommand));
        if (!reader.CanWrite) tasks = tasks.Where(Not(s_writerCommand));
        return tasks;
    }

    private static Expression<Func<T, bool>> Not<T>(Expression<Func<T, bool>> rule) =>
        Expression.Lambda<Func<T, bool>>(Expression.Not(rule.Body), rule.Parameters);

    private static Expression<Func<T, bool>> AnyOf<T>(IEnumerable<Expression<Func<T, bool>>> rules) => Combine(rules, Expression.OrElse);

    private static Expression<Func<T, bool>> AllOf<T>(IEnumerable<Expression<Func<T, bool>>> rules) => Combine(rules, Expression.AndAlso);

    // One flat condition that every database provider translates, where a nested "Any" over a list is not.
    private static Expression<Func<T, bool>> Combine<T>(
        IEnumerable<Expression<Func<T, bool>>> rules, Func<Expression, Expression, Expression> join)
    {
        var subject = Expression.Parameter(typeof(T), "subject");
        return Expression.Lambda<Func<T, bool>>(
            rules.Select(rule => (Expression)Expression.Invoke(rule, subject)).Aggregate(join), subject);
    }
}
