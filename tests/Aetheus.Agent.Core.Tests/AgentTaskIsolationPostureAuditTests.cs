// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Executors;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// Incident of 2026-11-29 and user decision of 2026-12-01 (L21): each Linux step runs in its own cgroup beside the
/// agent's, through the unit's delegated cgroup subtree. The right is granted by the agent's own unit, bounded to
/// that unit's cgroup and the memory controller; never through sudoers, and never through a polkit rule (systemd 255
/// checks StartTransientUnit with no unit name, so a rule letting the agent account run systemd-run would let it
/// start any unit as root).
/// </summary>
public sealed class AgentTaskIsolationPostureAuditTests
{
    private const string UnitCgroup = "/sys/fs/cgroup/system.slice/aetheus-agent.service";

    [Fact]
    public void Unit_DelegatesOnlyItsOwnCgroup_ForTheMemoryControllerOnly()
    {
        var unit = LinuxHostConfigTemplates.Read("agent/aetheus-agent.service");
        var lines = unit.Split('\n');

        Assert.Equal("Delegate=memory", Assert.Single(lines, line => line.StartsWith("Delegate=", StringComparison.Ordinal)));
        // The one cgroupfs path the sandbox leaves writable is the unit's own cgroup ("-": absent under cgroup v1);
        // the rest of /sys/fs/cgroup stays read-only.
        var cgroupPaths = lines
            .Where(line => line.StartsWith("ReadWritePaths=", StringComparison.Ordinal))
            .SelectMany(line => line["ReadWritePaths=".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(path => path.Contains("/sys/fs/cgroup", StringComparison.Ordinal));
        Assert.Equal("-" + UnitCgroup, Assert.Single(cgroupPaths));
        Assert.Contains("ProtectControlGroups=true", lines);
        // That path is the cgroup of the unit the installer writes.
        Assert.Contains("SERVICE_NAME=\"aetheus-agent\"", ReadInstaller(), StringComparison.Ordinal);
        Assert.Contains("SYSTEMD_UNIT_PATH=\"/etc/systemd/system/${SERVICE_NAME}.service\"", ReadInstaller(), StringComparison.Ordinal);
    }

    [Fact]
    public void Unit_GivesMemoryHighToEachStep_NotToTheAgentWithItsSteps()
    {
        var lines = LinuxHostConfigTemplates.Read("agent/aetheus-agent.service").Split('\n');

        Assert.Contains($"Environment={TaskProcessScope.TaskMemoryHighVariable}=#{{AGENT_MEMORY_HIGH}}#", lines);
        Assert.DoesNotContain(lines, line => line.StartsWith("MemoryHigh=", StringComparison.Ordinal));
        // The agent and all its steps stay bounded together.
        Assert.Contains("MemoryMax=#{AGENT_MEMORY_MAX}#", lines);
        Assert.Contains("MemorySwapMax=#{AGENT_MEMORY_SWAP_MAX}#", lines);
        Assert.Contains("OOMPolicy=continue", lines);
    }

    [Fact]
    public void Installer_GrantsNoTransientUnitRight_ThroughSudoersOrPolkit()
    {
        var hostConfig = Path.Combine(RepositoryScan.Root, "deploy", "agent-host-config");
        var sudoers = Directory.EnumerateFiles(hostConfig, "*", SearchOption.AllDirectories)
            .Where(file => file.Replace('\\', '/').Contains("/sudoers.d/", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(sudoers);
        foreach (var file in sudoers)
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("systemd-run", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/sys/fs/cgroup", text, StringComparison.Ordinal);
            Assert.DoesNotContain("cgroup", text, StringComparison.OrdinalIgnoreCase);
        }

        var everything = string.Join('\n', Directory.EnumerateFiles(hostConfig, "*", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .Append(ReadInstaller()));
        Assert.DoesNotContain("/etc/polkit-1", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("polkit.addRule", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("org.freedesktop.systemd1.manage-units", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("systemd-run", ReadInstaller(), StringComparison.Ordinal);
    }

    private static string ReadInstaller() =>
        File.ReadAllText(Path.Combine(RepositoryScan.Root, "deploy", "agent-installer", "install-agent-linux.sh"));
}
