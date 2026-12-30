// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Servers.AgentWizard;

namespace Aetheus.Front.Tests.Pages.Servers;

/// <summary>
/// AET-5: root runs the archive the wizard's command extracts, so its folder is one mktemp has just created, removed at the
/// end. The commands themselves run, beside another account that takes names in /tmp first, in
/// <c>tests/agent-installer-links/extraction.sh</c>.
/// </summary>
public class AgentInstallCommandsTests
{
    [Fact]
    public void BuildLinux_WorksInAFolderJustCreatedAndRemovesIt()
    {
        var commands = AgentInstallCommands.BuildLinux("https://api.example.test", insecureTls: false, " --enable-docker");

        Assert.Equal(
        [
            "AETHEUS_DIR=\"$(mktemp -d)\" && curl -fsSL -o \"$AETHEUS_DIR/agent.tar.gz\" https://api.example.test/downloads/aetheus-agent-linux-x64.tar.gz",
            "mkdir \"$AETHEUS_DIR/agent\" && tar xzf \"$AETHEUS_DIR/agent.tar.gz\" -C \"$AETHEUS_DIR/agent\"",
            "sudo sh \"${AETHEUS_DIR:?}/agent/install-agent-linux.sh\" -y --server-url https://api.example.test --enable-docker; s=$?; rm -rf \"${AETHEUS_DIR:?}\"; (exit $s)"
        ], commands);
        Assert.All(commands, command => Assert.DoesNotContain("/tmp", command, StringComparison.Ordinal));
    }

    [Fact]
    public void BuildLinux_BypassesTlsOnlyWhenAsked()
    {
        var commands = AgentInstallCommands.BuildLinux("https://localhost:5301", insecureTls: true, string.Empty);

        Assert.Contains("curl -fsSL -k -o ", commands[0], StringComparison.Ordinal);
        Assert.Contains("--server-url https://localhost:5301 --allow-insecure-certs;", commands[2], StringComparison.Ordinal);
    }
}
