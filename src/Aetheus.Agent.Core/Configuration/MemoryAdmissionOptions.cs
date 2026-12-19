// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Agent.Core.Configuration;

/// <summary>
/// The memory a host must have available before the agent starts one more task beside the ones already
/// running (incident of 2026-11-27: a compile and a deployment started side by side took a 16 GB host to its
/// last page). The threshold is the larger of <see cref="MinimumAvailableMiB"/> and
/// <see cref="MinimumAvailablePercent"/> of the host's total memory. Section <c>Aetheus:MemoryAdmission</c>.
/// </summary>
public sealed class MemoryAdmissionOptions
{
    public const int DefaultMinimumAvailableMiB = 2048;
    public const int DefaultMinimumAvailablePercent = 15;

    /// <summary>False turns the admission check off: tasks start whatever memory is left.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Floor of the threshold, in MiB.</summary>
    public int MinimumAvailableMiB { get; set; } = DefaultMinimumAvailableMiB;

    /// <summary>Share of the host's total memory the threshold never goes below.</summary>
    public int MinimumAvailablePercent { get; set; } = DefaultMinimumAvailablePercent;
}
