// SPDX-License-Identifier: EUPL-1.2
using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace Aetheus.Shared.Components.Tasks;

/// <summary>
/// An agent tells the control plane it keeps its queued work waiting because the host has too little memory
/// available to start one more task beside the running ones (<see cref="Holding"/> true), or that the wait
/// is over (false). The figures are in MiB.
/// </summary>
public sealed record AgentMemoryHoldRequest
{
    public bool Holding { get; init; }

    [Range(0, 16_777_216)]
    public long AvailableMiB { get; init; }

    [Range(0, 16_777_216)]
    public long ThresholdMiB { get; init; }
}

/// <summary>
/// The waiting reason a pipeline run shows while its queued step waits for memory on its agent. Stored on the
/// run in English like every other scheduler reason; the page recognises it and says it in the reader's
/// language. The sentence holds the threshold and not the current reading, so the "waiting since" clock
/// (reset when the reason text changes) measures the whole wait.
/// </summary>
public static class AgentMemoryWait
{
    private const string Prefix = "Waiting for free memory on agent '";
    private const string Middle = "': the next step starts once ";
    private const string Suffix = " MiB are available.";

    public static string Format(string serverName, long thresholdMiB) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}{serverName}{Middle}{thresholdMiB}{Suffix}");

    /// <summary>The start every memory wait of <paramref name="serverName"/> shares, whatever its threshold.</summary>
    public static string PrefixFor(string serverName) => Prefix + serverName + Middle;

    public static bool IsAgentMemoryWait(string? reason) =>
        reason is not null && reason.StartsWith(Prefix, StringComparison.Ordinal);

    public static bool TryParse(string? reason, out string serverName, out long thresholdMiB)
    {
        serverName = string.Empty;
        thresholdMiB = 0;
        if (!IsAgentMemoryWait(reason) || !reason!.EndsWith(Suffix, StringComparison.Ordinal))
            return false;
        var middle = reason.LastIndexOf(Middle, StringComparison.Ordinal);
        if (middle < Prefix.Length)
            return false;
        var number = reason[(middle + Middle.Length)..^Suffix.Length];
        if (!long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out thresholdMiB))
            return false;
        serverName = reason[Prefix.Length..middle];
        return true;
    }
}
