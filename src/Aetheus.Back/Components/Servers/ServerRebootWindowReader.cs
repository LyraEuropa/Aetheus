// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Back.Components.Servers;

/// <summary>Where a known reboot window comes from (O-31, option B).</summary>
public enum RebootWindowSource
{
    /// <summary>A daily reboot Aetheus schedules (recette R-8).</summary>
    Aetheus = 0,

    /// <summary>A reboot the machine decides by itself, as its agent read it (recette R-11: cron, timer, unattended-upgrades).</summary>
    Machine = 1
}

/// <summary>One known reboot window of a server: the host is away from <see cref="StartUtc"/> to <see cref="EndUtc"/>.</summary>
public sealed record RebootWindow(int ServerId, string ServerName, RebootWindowSource Source, DateTime StartUtc, DateTime EndUtc)
{
    /// <summary>How long a reboot keeps a host and its agent away: the reboot itself, then the agent's restart and first
    /// heartbeat. The planner's minimum duration (user decision 2026-11-25), not the 5 minutes it draws for the reboot alone.</summary>
    public static readonly TimeSpan Length = TimeSpan.FromMinutes(ScheduleDefaults.MinimumMinutes);

    public bool Overlaps(DateTime fromUtc, DateTime toUtc) => StartUtc < toUtc && EndUtc > fromUtc;
}

/// <summary>
/// O-31 (option B of 2026-12-13): the known reboot windows of servers, for the launch guard and the runner placement of the
/// Pipelines module: the daily reboots Aetheus schedules (enabled schedules, every occurrence; one still waiting for what
/// runs on its server keeps its window open until it is settled) and the reboots the machines decide by themselves, as
/// their agents last read them. A conditional machine reboot (unattended-upgrades) counts: it may happen. O-31b: a
/// schedule left on a Windows server does not count (Aetheus reboots Linux hosts only, decision of 2026-12-13).
/// </summary>
public interface IServerRebootWindowReader
{
    /// <summary>What can reboot these servers, read once (two queries); the windows over any range come from it in memory,
    /// so a caller asks for the run's expected duration only when a server has something that may reboot it.</summary>
    Task<RebootWindowSources> LoadAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct);
}

/// <summary>The reboot sources of a set of servers, as <see cref="IServerRebootWindowReader.LoadAsync"/> read them.</summary>
public sealed class RebootWindowSources
{
    private readonly List<RebootScheduleSource> _schedules;
    private readonly List<MachineRebootRow> _machines;
    private readonly DateTime _nowUtc;

    internal RebootWindowSources(List<RebootScheduleSource> schedules, List<MachineRebootRow> machines, DateTime nowUtc)
    {
        _schedules = schedules;
        _machines = machines;
        _nowUtc = nowUtc;
    }

    /// <summary>Nothing may reboot any of the servers: no window, whatever the range.</summary>
    public bool IsEmpty => _schedules.Count == 0 && _machines.Count == 0;

    /// <summary>Something may reboot this server (a schedule, or a machine reading that may plan a reboot).</summary>
    public bool MayReboot(int serverId) =>
        _schedules.Exists(source => source.Schedule.ServerId == serverId) || _machines.Exists(row => row.ServerId == serverId);

    /// <summary>D21-28: the reboots the machines decide by themselves only. A reboot Aetheus schedules never kills a step
    /// (it waits while one runs) and is held at dispatch only while it really happens
    /// (<see cref="IServerRebootProgressReader"/>), so it no longer holds a launch hours ahead.</summary>
    public RebootWindowSources MachineManagedOnly() => new([], _machines, _nowUtc);

    /// <summary>The windows that overlap the range, in start order.</summary>
    public IReadOnlyList<RebootWindow> Between(DateTime fromUtc, DateTime toUtc)
    {
        if (IsEmpty || toUtc <= fromUtc) return [];

        // A window that started up to one length before the range still covers its beginning.
        var lookFrom = fromUtc - RebootWindow.Length;
        List<RebootWindow> windows = [];
        foreach (var source in _schedules)
        {
            windows.AddRange(ServerRebootOccurrences.Between(source.Schedule, lookFrom.AddTicks(-1), toUtc)
                .Select(start => new RebootWindow(source.Schedule.ServerId, source.ServerName, RebootWindowSource.Aetheus, start, start + RebootWindow.Length)));
            if (PostponedWindow(source) is { } postponed) windows.Add(postponed);
        }

        foreach (var row in _machines)
        {
            windows.AddRange(MachineRebootPlan.Build(row, lookFrom, toUtc, _nowUtc)
                .SelectMany(action => action.Occurrences)
                .Select(occurrence => new RebootWindow(row.ServerId, row.ServerName, RebootWindowSource.Machine,
                    occurrence.StartUtc, occurrence.StartUtc + RebootWindow.Length)));
        }

        return [.. windows.Where(window => window.Overlaps(fromUtc, toUtc)).OrderBy(window => window.StartUtc)];
    }

    /// <summary>D21-28: a postponed occurrence keeps new stages off its server until it leaves or is skipped, so another
    /// runner is worth more during all that time, not only during the usual length of a reboot.</summary>
    private static RebootWindow? PostponedWindow(RebootScheduleSource source) =>
        source.Schedule is { LastOutcome: RebootScheduleOutcome.Postponed, LastOccurrenceUtc: { } occurrence }
        && source.Schedule.UpdatedAtUtc <= occurrence
            ? new RebootWindow(source.Schedule.ServerId, source.ServerName, RebootWindowSource.Aetheus,
                occurrence, occurrence + ServerRebootOrder.MaxPostponement)
            : null;
}

internal sealed class ServerRebootWindowReader(IServerRebootRepository repository, TimeProvider clock) : IServerRebootWindowReader
{
    public async Task<RebootWindowSources> LoadAsync(IReadOnlyCollection<int> serverIds, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (serverIds.Count == 0) return new RebootWindowSources([], [], now);

        var (schedules, machines) = await repository.GetRebootSourcesAsync(serverIds, ct).ConfigureAwait(false);
        // O-31b: Aetheus reboots Linux hosts only (decision of 2026-12-13); a schedule left on a Windows server never fires
        // a reboot, so it holds no run and steers no stage away.
        return new RebootWindowSources(
            [.. schedules.Where(source => !OsTypeHelper.IsWindows(source.OsType, source.OsDescription))], machines, now);
    }
}
