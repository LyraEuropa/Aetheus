// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Back.Components.Pipelines;

/// <summary>
/// Since when each trigger step that declares <c>skip_without_agent</c> has been seen without an online agent of its system,
/// one reading per reconciliation sweep. Kept in memory by the sweep's service, a singleton: a step is skipped only after an
/// absence the sweep watched from start to end, so an agent that was away for a moment (its own update, a restart of the
/// backend, which disconnects every agent) never skips anything. After a restart of the backend, a sweep that failed or a
/// change of leader the watch starts again (<see cref="Forget"/>).
/// Read and written by one sweep at a time.
/// </summary>
internal sealed class PipelineTriggerAgentAbsence
{
    private readonly Dictionary<int, DateTime> _since = [];
    private readonly HashSet<int> _read = [];

    /// <summary>The step has no online agent at <paramref name="now"/>: for how long that has lasted.</summary>
    public TimeSpan Absent(int stepId, DateTime now)
    {
        _read.Add(stepId);
        if (_since.TryAdd(stepId, now)) return TimeSpan.Zero;
        return now - _since[stepId];
    }

    /// <summary>The step has an agent, or no longer needs one: a later absence starts from zero.</summary>
    public void Present(int stepId) => _since.Remove(stepId);

    /// <summary>Forgets every absence: the steps were not watched for a time (a sweep that failed before it had read them all,
    /// a leadership held elsewhere), and an agent may have been online meanwhile.</summary>
    public void Forget()
    {
        _since.Clear();
        _read.Clear();
    }

    /// <summary>End of a sweep: forgets the steps this sweep did not read as without agent (ended, started, cancelled).</summary>
    public void EndSweep()
    {
        foreach (var stepId in _since.Keys.Where(stepId => !_read.Contains(stepId)).ToList()) _since.Remove(stepId);
        _read.Clear();
    }
}
