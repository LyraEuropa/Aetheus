// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Aetheus.Back.Components.Servers;

namespace Aetheus.Back.Components.Pipelines;

/// <summary>A launch that would overlap a known reboot window: when it may start, and the window that holds it.</summary>
public sealed record PipelineRebootWindowHold(DateTime UntilUtc, RebootWindow Window, int ExpectedMinutes)
{
    /// <summary>The run's waiting reason and the refusal's English text (the front translates the refusal by its code).</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"Held until {UntilUtc:yyyy-MM-dd HH:mm} UTC: its expected duration ({ExpectedMinutes} min) would overlap the {SourceText} reboot of server '{Window.ServerName}' at {Window.StartUtc:yyyy-MM-dd HH:mm} UTC. {WaitMarker}");

    /// <summary>The fragment every reboot-window wait carries, so a reader of <c>WaitingReason</c> recognises it.</summary>
    internal const string WaitMarker = "(O-31 reboot window)";

    private string SourceText => Window.Source == RebootWindowSource.Aetheus ? AetheusScheduledText : "machine-managed";

    /// <summary>The source of a hold taken for an Aetheus-scheduled reboot before D21-28; such a stored hold is no longer
    /// honoured (<see cref="PipelineRunRebootHoldRepository"/>).</summary>
    internal const string AetheusScheduledText = "Aetheus-scheduled";

    /// <summary>True when a stored waiting reason is a launch hold for an Aetheus-scheduled reboot (taken before D21-28).</summary>
    internal static bool IsAetheusScheduledHold(string? waitingReason) =>
        waitingReason is { } reason && reason.Contains(WaitMarker, StringComparison.Ordinal)
        && reason.Contains($"the {AetheusScheduledText} reboot", StringComparison.Ordinal);
}

/// <summary>
/// O-31 (option B of 2026-12-13, decision of 2026-12-01: no candidate, nightly or long run overlaps the nightly reboot): a
/// run whose expected duration would overlap a known reboot window of a server it needs is held until the window ends, or
/// refused at preflight when its caller asked for an immediate start. D21-28 (user decision 2026-12-21): only a reboot the
/// machine decides by itself (cron, timer, unattended-upgrades) holds a launch now, since nothing waits for its steps. The
/// nightly reboot Aetheus schedules no longer holds a launch hours ahead: it postpones while a step runs, and a stage is
/// held only while it really happens (<see cref="IServerRebootProgressReader"/>, at dispatch).
///
/// "A server it needs": for every runner selector of the launched chain (the preflight's candidate sets, children
/// included), the run is exposed when EVERY server that selector may use NOW has a window in the run's span; a selector
/// with one such server out of any window can run there, and the placement (<see cref="IPipelineRebootWindowPlacement"/>)
/// sends the stage to it. O-31b: "may use now" is what the placement requires of a replacement
/// (<see cref="RunnerLoadOrdering.WhereAvailableFor"/>: online, enabled, capable, the stage's OS, Docker, shell and
/// containers-only policy), so an offline or incapable server never lifts a hold the placement could not honour. The
/// expected duration is the one the planner shows for the pipeline (its latest successful run's execution time, else its
/// latest completed run's, else 60 minutes; at least 15 minutes, user decisions 2026-11-25 and 2026-11-27): the guard and
/// the planner never disagree on a run's length. It is read only when some selector has a server that may reboot.
///
/// A stage with no selector at all (no pool, environment or agent; with O-34 no <c>os:</c> either) is not an empty set: the
/// preflight's candidate query (<c>FindCandidateTargetServerIdsAsync</c>) adds the dispatch's organization-wide fallback,
/// every pipeline runner of the organization, so such a stage is judged on the whole eligible fleet. A set is empty when no
/// server can take the stage now; there is then no server whose window to overlap, and the run waits for a runner whatever
/// the guard says. Empty sets are therefore ignored, and a chain made only of them is never held.
/// </summary>
public interface IPipelineRebootWindowGuard
{
    Task<PipelineRebootWindowHold?> FindHoldAsync(
        int pipelineId, IReadOnlyList<PipelineRunnerCandidateSet> candidateSets, DateTime startUtc, CancellationToken ct);
}

internal sealed class PipelineRebootWindowGuard(
    IServerRebootWindowReader windows, IPipelineScheduleRepository durations, IPipelineRunnerTargetReader targets)
    : IPipelineRebootWindowGuard
{
    // Back-to-back windows (a machine reboot, then Aetheus's) move the start more than once; bounded all the same.
    private const int MaxShifts = 8;

    public async Task<PipelineRebootWindowHold?> FindHoldAsync(
        int pipelineId, IReadOnlyList<PipelineRunnerCandidateSet> candidateSets, DateTime startUtc, CancellationToken ct)
    {
        List<PipelineRunnerCandidateSet> configured = [.. candidateSets.Where(set => set.ServerIds.Count > 0)];
        if (configured.Count == 0) return null;

        // The reboot sources first: without one, no window, and neither the fleet nor the duration is read.
        // D21-28: only a reboot the machine decides by itself holds a launch; Aetheus's nightly reboot waits for the steps
        // that run and holds new stages only while it happens (IServerRebootProgressReader, at dispatch).
        var sources = (await windows.LoadAsync([.. configured.SelectMany(set => set.ServerIds).Distinct()], ct).ConfigureAwait(false))
            .MachineManagedOnly();
        if (sources.IsEmpty) return null;

        List<IReadOnlyCollection<int>> sets = [];
        foreach (var set in configured.Where(set => set.ServerIds.Any(sources.MayReboot)))
        {
            var available = await targets.FilterAvailableRunnerIdsAsync(set.ServerIds, set.Needs, ct).ConfigureAwait(false);
            if (available.Count > 0 && available.TrueForAll(sources.MayReboot)) sets.Add(available);
        }

        if (sets.Count == 0) return null;

        var minutes = await ExpectedMinutesAsync(durations, pipelineId, ct).ConfigureAwait(false);
        var length = TimeSpan.FromMinutes(minutes);
        var start = startUtc;
        RebootWindow? first = null;
        for (var shift = 0; shift < MaxShifts; shift++)
        {
            var blocking = Blocking(sets, sources.Between(start, start + length));
            if (blocking.Count == 0) break;
            first ??= blocking[0];
            start = blocking.Max(window => window.EndUtc);
        }

        return first is null ? null : new PipelineRebootWindowHold(start, first, minutes);
    }

    /// <summary>The windows of the selectors whose every server is in a window over the span.</summary>
    internal static List<RebootWindow> Blocking(IEnumerable<IReadOnlyCollection<int>> sets, IReadOnlyList<RebootWindow> found)
    {
        var byServer = found.GroupBy(window => window.ServerId).ToDictionary(group => group.Key, group => group.ToList());
        return [.. sets
            .Where(set => set.All(byServer.ContainsKey))
            .SelectMany(set => set.SelectMany(server => byServer[server]))
            .Distinct()
            .OrderBy(window => window.StartUtc)];
    }

    /// <summary>The run's expected duration as the planner shows it; shared with the placement (O-31b), so the launch
    /// guard and the choice of a runner judge a run on the same length.</summary>
    internal static async Task<int> ExpectedMinutesAsync(IPipelineScheduleRepository durations, int pipelineId, CancellationToken ct)
    {
        int[] ids = [pipelineId];
        if ((await durations.GetLastSuccessMinutesAsync(ids, ct).ConfigureAwait(false)).TryGetValue(pipelineId, out var success))
            return ScheduleDefaults.AtLeastMinimum(success);
        if ((await durations.GetLastCompletedMinutesAsync(ids, ct).ConfigureAwait(false)).TryGetValue(pipelineId, out var last))
            return ScheduleDefaults.AtLeastMinimum(last);
        return ScheduleDefaults.PlannedMinutes;
    }
}
