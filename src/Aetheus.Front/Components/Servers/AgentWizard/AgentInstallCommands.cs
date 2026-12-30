// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Front.Components.Servers.AgentWizard;

/// <summary>
/// The Linux commands of the Add-Agent wizard, for the install step (<see cref="WizardInstallInstructions"/>) and for the
/// "copy all commands" summary (<see cref="AddAgent"/>). The archive is downloaded and extracted in a folder mktemp has
/// just created for the operator alone, never under a name another account of the host could have taken first: root runs
/// what it holds. The three commands go in the same shell, one after the other or joined by <c>&amp;&amp;</c>.
/// </summary>
internal static class AgentInstallCommands
{
    /// <summary>Download, extract, then install and remove the folder; the last one keeps the installer's exit code.</summary>
    public static string[] BuildLinux(string server, bool insecureTls, string moduleFlags)
    {
        var insecure = insecureTls ? "-k " : string.Empty;
        var options = (insecureTls ? " --allow-insecure-certs" : string.Empty) + moduleFlags;
        return
        [
            $$"""
            AETHEUS_DIR="$(mktemp -d)" && curl -fsSL {{insecure}}-o "$AETHEUS_DIR/agent.tar.gz" {{server}}/downloads/aetheus-agent-linux-x64.tar.gz
            """,
            """
            mkdir "$AETHEUS_DIR/agent" && tar xzf "$AETHEUS_DIR/agent.tar.gz" -C "$AETHEUS_DIR/agent"
            """,
            $$"""
            sudo sh "${AETHEUS_DIR:?}/agent/install-agent-linux.sh" -y --server-url {{server}}{{options}}; s=$?; rm -rf "${AETHEUS_DIR:?}"; (exit $s)
            """
        ];
    }
}
