// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Agent.Core.Services;

/// <summary>Expose the installer root-owned helper directory through <see cref="VariableName"/> so
/// tasks use the agent actual helper paths.</summary>
internal static class AgentHelperPaths
{
    internal const string VariableName = "AGENT_HELPERS_DIR";

    /// <summary>The Linux installer's directory (<c>install-agent-linux.sh</c>, AETHEUS_HELPER_DIR).
    /// There is no equivalent on Windows, where nothing is published.</summary>
    internal const string LinuxDirectory = "/usr/local/lib/aetheus";

    /// <summary>The root-owned firewall helper the sudoers grant names. The firewall collector reads the
    /// status through it and the firewall executor changes rules through it.</summary>
    internal const string FirewallHelper = LinuxDirectory + "/aetheus-firewall";

    /// <summary>O-36: the root oneshot unit that applies the system updates before a scheduled reboot (installed by
    /// <c>--enable-host-system-update</c>). The agent starts it through the exact <c>aetheus-system-update</c> sudoers
    /// grant and reads its state without privilege.</summary>
    internal const string SystemUpdateUnit = "aetheus-system-update.service";

    /// <summary>O-36: the root-owned helper the unit runs (the agent never runs it itself).</summary>
    internal const string SystemUpdateHelper = LinuxDirectory + "/aetheus-system-update";

    /// <summary>O-36: the output of the unit's last run, written by the helper (world-readable, root-owned).</summary>
    internal const string SystemUpdateLog = "/var/lib/aetheus-system-update/last-run.log";
}
