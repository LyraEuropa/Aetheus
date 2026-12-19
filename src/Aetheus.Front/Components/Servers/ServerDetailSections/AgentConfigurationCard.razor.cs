// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>
/// The agent's reported configuration on the server page: backend address, directories, account, posture and
/// heartbeat cadence, then the memory limits its cgroup applies with the overrides the installer recorded. A cgroup
/// value is the kernel's (<c>max</c> or bytes), shown as "unlimited" or a size; a recorded value is a systemd size,
/// shown as written (<c>infinity</c> as "unlimited").
/// </summary>
public partial class AgentConfigurationCard
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The configuration of the last heartbeat that carried one; null for an agent that never reported it.</summary>
    [Parameter] public AgentConfigurationDto? Configuration { get; set; }

    private string OrNotReported(string? value) =>
        string.IsNullOrWhiteSpace(value) ? L["AgentConfig_NotReportedValue"] : value;

    private string HeartbeatText(int? seconds) => seconds is { } value
        ? string.Format(CultureInfo.CurrentCulture, L["AgentConfig_HeartbeatSeconds"], value)
        : L["AgentConfig_NotReportedValue"];

    private string LimitText(string? cgroupValue, string? recordedValue)
    {
        var effective = cgroupValue switch
        {
            null => L["AgentConfig_Unreadable"].Value,
            "max" => L["AgentConfig_Unlimited"].Value,
            _ when long.TryParse(cgroupValue, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                => DisplayFormatting.Size(bytes),
            _ => L["AgentConfig_Unreadable"].Value
        };
        return recordedValue is null
            ? effective
            : $"{effective} ({string.Format(CultureInfo.CurrentCulture, L["AgentConfig_Recorded"], RecordedText(recordedValue))})";
    }

    private string OverridesText(AgentMemoryLimitsDto limits) =>
        limits is { RecordedMemoryMax: null, RecordedMemoryHigh: null, RecordedMemorySwapMax: null }
            ? L["AgentConfig_InstallerDefaults"]
            : string.Join(", ", new[]
                {
                    ("MemoryMax", limits.RecordedMemoryMax),
                    ("MemoryHigh", limits.RecordedMemoryHigh),
                    ("MemorySwapMax", limits.RecordedMemorySwapMax)
                }
                .Where(entry => entry.Item2 is not null)
                .Select(entry => $"{entry.Item1}={RecordedText(entry.Item2!)}"));

    // Incident of 2026-11-29: whether each step runs in its own cgroup, so its memory pressure never throttles the
    // agent; otherwise the agent's reason.
    private string TaskIsolationText(AgentMemoryLimitsDto limits) => limits.TasksIsolated switch
    {
        true => string.Format(CultureInfo.CurrentCulture, L["AgentConfig_TaskIsolated"], LimitText(limits.TaskMemoryHigh, null)),
        false => string.Format(CultureInfo.CurrentCulture, L["AgentConfig_TaskNotIsolated"], OrNotReported(limits.TaskIsolationReason)),
        null => L["AgentConfig_NotReportedValue"]
    };

    private string RecordedText(string value) =>
        value == "infinity" ? L["AgentConfig_Unlimited"].Value.ToLower(CultureInfo.CurrentCulture) : value;
}
