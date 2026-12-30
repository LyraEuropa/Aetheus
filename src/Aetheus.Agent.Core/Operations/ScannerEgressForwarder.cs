// SPDX-License-Identifier: EUPL-1.2
using System.Diagnostics;
using System.Globalization;
using System.Net;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// D22-WSCAN: the way from a scan's internal network to the egress relay when the agent runs beside Docker Desktop.
/// <para>
/// There the gateway of the network is an address of Docker Desktop's virtual machine: Windows cannot listen on it, and a
/// container of an <c>--internal</c> network has no route to Windows, <c>host.docker.internal</c> included. Taking the
/// scanner off its internal network would give it the whole internet, relay or not. So the relay listens on the loopback
/// of Windows, and this container, on the scan's internal network and on Docker's default bridge, passes each connection
/// on to it, byte for byte and to that one port only.
/// </para>
/// <para>
/// It decides nothing and knows no secret: the credentials and the allowlist stay checked by
/// <see cref="RestrictedScannerEgress"/>, exactly as on Linux. It listens on the internal network only, runs no
/// repository content, and is locked down like a scanner. Its image is the pinned Node.js one the manifest already uses
/// for eslint, so nothing new is trusted.
/// </para>
/// </summary>
internal static class ScannerEgressForwarder
{
    internal const string ImageScannerKey = "eslint";
    internal const string NetworkAlias = "aetheus-egress";
    private const string RelayHost = "host.docker.internal";

    /// <summary>Enough for the first pull of the image; the step's own timeout still applies.</summary>
    private const int StartTimeoutSeconds = 600;
    private const int CommandTimeoutSeconds = 30;

    /// <summary>Half-open connections are kept, so that a client which closes its sending side still gets its answer. The
    /// container leaves on its own after the longest time a step may take: an agent that died cannot remove it.</summary>
    internal const string ForwardScript = """
        const net = require("node:net");
        const [address, host, port, lifetimeSeconds] = process.argv.slice(1);
        setTimeout(() => process.exit(0), Number(lifetimeSeconds) * 1000);
        net.createServer({ allowHalfOpen: true }, client => {
          const relay = net.connect({ host, port: Number(port), allowHalfOpen: true });
          const fail = () => { client.destroy(); relay.destroy(); };
          client.on("error", fail).on("close", () => relay.destroySoon());
          relay.on("error", fail).on("close", () => client.destroySoon());
          client.pipe(relay);
          relay.pipe(client);
        }).listen(Number(port), address);
        """;

    /// <summary>Run inside the forwarder: a request without credentials, sent the way the scanner sends its own, until the
    /// relay refuses it with its 407. Proves the whole path before the scanner starts.</summary>
    internal const string ProbeScript = """
        const net = require("node:net");
        const [address, port] = process.argv.slice(1);
        const deadline = Date.now() + 15000;
        const attempt = () => {
          let answer = "";
          const socket = net.connect({ host: address, port: Number(port) });
          socket.setTimeout(3000, () => socket.destroy());
          socket.on("connect", () => socket.write("CONNECT aetheus.invalid:443 HTTP/1.1\r\n\r\n"));
          socket.on("data", data => { answer += data; });
          socket.on("error", () => {});
          socket.on("close", () => {
            if (answer.startsWith("HTTP/1.1 407 ")) process.exit(0);
            if (Date.now() > deadline) process.exit(1);
            setTimeout(attempt, 250);
          });
        };
        attempt();
        """;

    internal static string NewName() => $"aetheus-scan-egress-{Guid.NewGuid():N}";

    internal static ProcessStartInfo RunCommand(string name, string networkName, int relayPort)
    {
        var image = ScannerManifestCatalog.Find(ImageScannerKey)?.Image;
        if (image is null || !image.Contains("@sha256:", StringComparison.Ordinal))
            throw new IOException("The scanner manifest pins no Node.js image for the egress forwarder.");
        var port = relayPort.ToString(CultureInfo.InvariantCulture);
        // "--name=x" in one argument: ScannerProcessRunner samples the usage of the container named by a "--name"
        // argument, which is the scanner's to publish.
        return Docker(
            "run", "--detach", "--rm", "--quiet", $"--name={name}", "--label", "aetheus.scan=true",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--read-only",
            "--user", AgentUserIdentity.ContainerUser(isWindowsHost: true),
            "--pids-limit", "64", "--memory", "128m", "--cpus", "1", "--cpu-shares", PipelineContainerCpuWeight.Shares,
            // It stands on two networks and must never route one to the other.
            "--sysctl", "net.ipv4.ip_forward=0",
            "--network", $"name={networkName},alias={NetworkAlias}", "--network", "bridge",
            "--add-host", $"{RelayHost}:host-gateway",
            "--entrypoint", "node", "--", image,
            "-e", ForwardScript, NetworkAlias, RelayHost, port,
            AgentRuntimeDefaults.MaximumTaskTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Starts the forwarder and returns its address on the scan's network. The caller removes it
    /// (<see cref="RemoveAsync"/>), also after a failure.</summary>
    internal static async Task<IPAddress> StartAsync(
        string name,
        string networkName,
        int relayPort,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        var started = await runner.RunAsync(
            RunCommand(name, networkName, relayPort), StartTimeoutSeconds, onOutput, ct).ConfigureAwait(false);
        if (started.ExitCode != 0 || started.TimedOut)
            throw new IOException("Restricted scanner egress forwarder start failed.");
        return await DockerAddressInspection.ReadAsync(
            Docker("inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{networkName}\").IPAddress}}}}", name),
            "Restricted scanner egress forwarder address inspection failed.", runner, onOutput, ct).ConfigureAwait(false);
    }

    internal static async Task ProbeAsync(
        string name,
        IPAddress address,
        int relayPort,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        var probe = await runner.RunAsync(
            Docker("exec", name, "node", "-e", ProbeScript, address.ToString(), relayPort.ToString(CultureInfo.InvariantCulture)),
            CommandTimeoutSeconds, onOutput, ct).ConfigureAwait(false);
        if (probe.ExitCode != 0 || probe.TimedOut)
            throw new IOException("Restricted scanner egress relay cannot be reached through Docker Desktop.");
    }

    internal static async Task<bool> RemoveAsync(
        string name, IScannerProcessRunner runner, Func<string, TaskLogLevel, Task> onOutput)
    {
        var removed = await runner.RunAsync(
            Docker("rm", "--force", name), CommandTimeoutSeconds, onOutput, CancellationToken.None).ConfigureAwait(false);
        return removed.ExitCode == 0 && !removed.TimedOut;
    }

    private static ProcessStartInfo Docker(params string[] arguments)
    {
        var process = ScannerOperationSupport.BaseProcess("docker");
        foreach (var argument in arguments) process.ArgumentList.Add(argument);
        return process;
    }
}
