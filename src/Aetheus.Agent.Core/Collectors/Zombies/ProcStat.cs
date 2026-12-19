// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Agent.Core.Collectors.Zombies;

/// <summary>
/// The fields of <c>/proc/&lt;pid&gt;/stat</c> the zombie sampler needs (proc(5)): <c>pid (comm) state ppid ...
/// starttime</c>. The command name may hold spaces and parentheses, so the fields are counted from the last
/// <c>)</c>. A line that does not have that shape reads as null.
/// </summary>
internal sealed record ProcStat(int Pid, string Command, char State, int ParentPid, long StartTicks)
{
    // Fields after the command: state is field 3 of proc(5), ppid field 4, starttime field 22.
    private const int StateIndex = 0;
    private const int ParentPidIndex = 1;
    private const int StartTimeIndex = 19;

    public static ProcStat? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var open = line.IndexOf('(', StringComparison.Ordinal);
        var close = line.LastIndexOf(')');
        if (open <= 0 || close < open) return null;
        if (!int.TryParse(line.AsSpan(0, open).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;

        var fields = line[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length <= StartTimeIndex || fields[StateIndex].Length != 1) return null;
        if (!int.TryParse(fields[ParentPidIndex], NumberStyles.None, CultureInfo.InvariantCulture, out var parentPid)) return null;
        if (!long.TryParse(fields[StartTimeIndex], NumberStyles.None, CultureInfo.InvariantCulture, out var startTicks)) return null;
        return new ProcStat(pid, line[(open + 1)..close], fields[StateIndex][0], parentPid, startTicks);
    }
}
