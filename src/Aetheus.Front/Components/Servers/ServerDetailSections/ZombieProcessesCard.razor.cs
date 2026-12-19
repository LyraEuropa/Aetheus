// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Servers.ServerDetailSections;

/// <summary>
/// O-37: the zombies the agent saw unreaped for at least a minute at the last heartbeat, and, when there is none now,
/// the last report that held some, since a zombie lasting a few minutes is gone before anyone looks. Each one names its
/// parent (the process that does not reap it) and the cgroups, which tell a docker container from an agent step.
/// </summary>
public partial class ZombieProcessesCard
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    /// <summary>The stored zombie status; null until a Linux agent reported one.</summary>
    [Parameter] public ZombieProcessStatusDto? Status { get; set; }

    /// <summary>The samples of a report, without a null list or null element a hand-written or older payload may hold.</summary>
    private static IEnumerable<ZombieProcessSampleDto> SamplesOf(ZombieProcessReportDto? report) =>
        (report?.Samples ?? []).Where(sample => sample is not null);

    private string LatestText(ZombieProcessReportDto? latest) => latest is null || latest.Count == 0
        ? L["Zombies_NoneNow"]
        : string.Format(CultureInfo.CurrentCulture, L["Zombies_Now"], latest.Count, SamplesOf(latest).Count());

    private string LastSeenText(ZombieProcessReportDto lastSeen, DateTime? atUtc) =>
        string.Format(CultureInfo.CurrentCulture, L["Zombies_LastSeen"],
            atUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? L["Zombies_Unknown"].Value, lastSeen.Count);

    private string SampleText(ZombieProcessSampleDto sample) =>
        string.Format(CultureInfo.CurrentCulture, L["Zombies_Sample"],
            sample.Pid, sample.Command ?? "?", sample.ParentPid, sample.ParentCommand ?? "?",
            DisplayFormatting.Duration(TimeSpan.FromSeconds(sample.UnreapedForSeconds)),
            sample.Cgroup ?? L["Zombies_Unknown"].Value, sample.ParentCgroup ?? L["Zombies_Unknown"].Value);
}
