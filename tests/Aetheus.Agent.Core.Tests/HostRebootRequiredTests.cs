// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Collectors.MachineReboot;

namespace Aetheus.Agent.Core.Tests;

/// <summary>O-31 (option A of 2026-12-13): a Linux agent says whether its host asks for a reboot, so the reboot Aetheus
/// schedules happens only when it is needed. Windows is out of scope (user decision 2026-12-13): its agent says nothing, so
/// Aetheus never reboots it. Fake files stand for the host.</summary>
public sealed class HostRebootRequiredTests
{
    private sealed class Files(params string[] existing) : IMachineRebootHostFiles
    {
        public string? ReadText(string path) => null;
        public IReadOnlyList<string> ListFiles(string directory) => [];
        public IReadOnlyList<string> ListDirectories(string directory) => [];
        public bool FileExists(string path) => existing.Contains(path, StringComparer.Ordinal);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Linux_RebootRequiredFilePresent_SaysTheHostNeedsAReboot()
    {
        var data = await new MachineRebootCollector(new Files("/var/run/reboot-required"), false, "Europe/Paris").CollectAsync(Ct);

        Assert.True(data.Collected);
        Assert.True(data.RebootRequired);
    }

    [Fact]
    public async Task Linux_WithoutAPackageProbe_SendsNoPackageCheckDate_SoTheBackendNeverRebootsOnIt()
    {
        var data = await new MachineRebootCollector(new Files("/var/run/reboot-required"), false, "Europe/Paris").CollectAsync(Ct);

        Assert.True(data.RebootRequired);
        Assert.Null(data.CollectedAtUtc);
    }

    [Fact]
    public async Task Linux_NoRebootRequiredFile_SaysTheHostNeedsNone()
    {
        var data = await new MachineRebootCollector(new Files(), false, "Europe/Paris").CollectAsync(Ct);

        Assert.False(data.RebootRequired);
    }

    [Fact]
    public async Task Windows_SaysNothing_SoItIsNeverRebootedByAetheus()
    {
        var data = await new MachineRebootCollector(new Files("/var/run/reboot-required"), true, null).CollectAsync(Ct);

        Assert.False(data.Collected);
        Assert.Null(data.RebootRequired);
    }
}
