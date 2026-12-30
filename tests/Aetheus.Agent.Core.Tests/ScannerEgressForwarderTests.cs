// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Aetheus.Agent.Core.Executors;
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

/// <summary>
/// D22-WSCAN: where the egress relay listens and how the scanner gets to it, on a Windows host (Docker Desktop) and on a
/// Linux one. Docker is a double that records every command, and the relay's socket one that records the address it was
/// asked to listen on and hands connections over in memory (NetworkListenerAuditTests: no listener in these tests). The
/// secret and the allowlist are the real ones. The path through a real Docker Desktop is not what these tests cover.
/// </summary>
public sealed class ScannerEgressForwarderTests
{
    private const string ForwarderAddress = "192.0.2.10";
    private readonly DockerDouble _docker = new();
    private readonly ListenerDouble _listener = new();

    private Task<RestrictedScannerEgress?> StartAsync(bool isWindowsHost) =>
        RestrictedScannerEgress.StartAsync(
            new ScannerManifestEntry { Execution = "container", Network = "bridge", AllowedDestinations = ["203.0.113.7"] },
            new Dictionary<string, string>(), _docker, (_, _) => Task.CompletedTask,
            TestContext.Current.CancellationToken, isWindowsHost, _listener.Listen);

    /// <summary>Under Docker Desktop the gateway is an address of the virtual machine: listening on it failed with "address
    /// not valid in its context", and every networked scan with it.</summary>
    [Fact]
    public async Task OnWindows_TheRelayListensOnTheLoopbackOnly_AndTheScannerIsSentToTheForwarder()
    {
        await using var egress = await StartAsync(isWindowsHost: true);

        Assert.NotNull(egress);
        Assert.Equal([IPAddress.Loopback], _listener.Addresses);
        Assert.Equal(ForwarderAddress, egress.ProxyHost);
        Assert.EndsWith($"@{ForwarderAddress}:{ListenerDouble.RelayPort}", egress.ProxyUrl, StringComparison.Ordinal);
        Assert.Equal(ListenerDouble.RelayPort, _docker.RelayPort);
    }

    [Fact]
    public async Task OnWindows_TheScanNetworkStaysInternal_AndTheForwarderIsLockedDownAndKnowsNoSecret()
    {
        await using var egress = await StartAsync(isWindowsHost: true);

        Assert.NotNull(egress);
        Assert.Contains("--internal", _docker.Command("network", "create"));
        var run = _docker.Command("run");
        AssertOption(run, "--cap-drop", "ALL");
        AssertOption(run, "--security-opt", "no-new-privileges");
        AssertOption(run, "--user", "65532:65532");
        AssertOption(run, "--sysctl", "net.ipv4.ip_forward=0");
        AssertOption(run, "--network", $"name={egress.NetworkName},alias={ScannerEgressForwarder.NetworkAlias}");
        AssertOption(run, "--add-host", "host.docker.internal:host-gateway");
        Assert.Contains("--read-only", run);
        Assert.DoesNotContain(run, argument => argument is "--publish" or "-p" or "--privileged" or "--mount" or "-v");
        Assert.Equal(
            ScannerManifestCatalog.Find(ScannerEgressForwarder.ImageScannerKey)!.Image, run[run.IndexOf("--") + 1]);
        // The usage a scan publishes is the scanner's: the process runner samples the container of a "--name" argument.
        Assert.DoesNotContain("--name", run);
        Assert.DoesNotContain(
            _docker.Commands.SelectMany(static command => command),
            argument => argument.Contains(egress.ProxyPassword, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnBothHosts_TheRelayWantsTheSecret_AndAnAuditedDestination(bool isWindowsHost)
    {
        await using var egress = await StartAsync(isWindowsHost);
        Assert.NotNull(egress);
        var credentials = "Proxy-Authorization: Basic " + Convert.ToBase64String(
            Encoding.ASCII.GetBytes($"{RestrictedScannerEgress.ProxyUserName}:{egress.ProxyPassword}")) + "\r\n";

        Assert.StartsWith(
            "HTTP/1.1 407 ", await _listener.AskAsync("CONNECT 203.0.113.7:443 HTTP/1.1\r\n\r\n"), StringComparison.Ordinal);
        Assert.Empty(await _listener.AskAsync($"CONNECT 198.51.100.9:443 HTTP/1.1\r\n{credentials}\r\n"));
    }

    [Fact]
    public async Task OnWindows_TheEndOfTheScan_RemovesTheForwarderThenTheNetwork_AndClosesTheRelay()
    {
        var egress = await StartAsync(isWindowsHost: true);
        Assert.NotNull(egress);

        await egress.DisposeAsync();

        Assert.Equal(["rm", "--force", _docker.ForwarderName], _docker.Commands[^2]);
        Assert.Equal(["network", "rm", egress.NetworkName], _docker.Commands[^1]);
        Assert.True(_listener.Stopped);
    }

    [Theory]
    [InlineData("run", "start failed")]
    [InlineData("inspect", "address inspection failed")]
    [InlineData("exec", "cannot be reached through Docker Desktop")]
    public async Task OnWindows_AForwarderThatDoesNotWork_StopsTheScan_AndLeavesNothing(string failing, string reason)
    {
        _docker.Failing = failing;

        var exception = await Assert.ThrowsAsync<IOException>(() => StartAsync(isWindowsHost: true));

        Assert.Contains(reason, exception.Message, StringComparison.Ordinal);
        Assert.Equal(["rm", "--force", _docker.ForwarderName], _docker.Commands[^2]);
        Assert.Equal(["network", "rm"], _docker.Commands[^1][..2]);
        Assert.True(_listener.Stopped);
    }

    [Fact]
    public async Task OnLinux_TheRelayListensOnTheGateway_AndThereIsNoForwarder()
    {
        var egress = await StartAsync(isWindowsHost: false);
        Assert.NotNull(egress);
        Assert.Equal([IPAddress.Parse(DockerDouble.Gateway)], _listener.Addresses);
        Assert.Equal(DockerDouble.Gateway, egress.ProxyHost);

        await egress.DisposeAsync();

        Assert.Equal(["network create", "network inspect", "network rm"], _docker.Commands.Select(static command => $"{command[0]} {command[1]}"));
    }

    private static void AssertOption(List<string> arguments, string name, string value) =>
        Assert.Contains(arguments.Zip(arguments.Skip(1)), pair => pair == (name, value));

    /// <summary>Records the docker commands and answers them; <see cref="Failing"/> exits 1.</summary>
    private sealed class DockerDouble : IScannerProcessRunner
    {
        internal const string Gateway = "192.0.2.1";
        private readonly ConcurrentQueue<List<string>> _commands = new();

        public string? Failing { get; set; }
        public List<List<string>> Commands => [.. _commands];
        public string ForwarderName => Command("run").Single(static argument => argument.StartsWith("--name=", StringComparison.Ordinal))["--name=".Length..];
        public int RelayPort => int.Parse(Command("run")[^2], System.Globalization.CultureInfo.InvariantCulture);

        public List<string> Command(params string[] start) => Commands.Single(command => command[..start.Length].SequenceEqual(start));

        public async Task<ExecutorResult> RunAsync(
            ProcessStartInfo process, int timeoutSeconds, Func<string, TaskLogLevel, Task> onOutput, CancellationToken ct)
        {
            Assert.Equal("docker", process.FileName);
            List<string> arguments = [.. process.ArgumentList];
            _commands.Enqueue(arguments);
            if (arguments[0] == Failing) return new ExecutorResult(1, false);
            if (arguments[0] == "inspect") await onOutput(ForwarderAddress, TaskLogLevel.Info);
            if (arguments[0] == "network" && arguments[1] == "inspect") await onOutput(Gateway, TaskLogLevel.Info);
            return new ExecutorResult(0, false);
        }
    }

    /// <summary>The relay's socket, in memory.</summary>
    private sealed class ListenerDouble : IScannerRelayListener
    {
        internal const int RelayPort = 50123;
        private readonly Channel<Stream> _connections = Channel.CreateUnbounded<Stream>();

        public List<IPAddress> Addresses { get; } = [];
        public bool Stopped { get; private set; }
        public int Port => RelayPort;

        public IScannerRelayListener Listen(IPAddress address)
        {
            Addresses.Add(address);
            return this;
        }

        public Task<Stream> AcceptAsync(CancellationToken ct) => _connections.Reader.ReadAsync(ct).AsTask();

        public void Stop() => Stopped = true;

        /// <summary>What the relay answers to a request before it closes the connection.</summary>
        public async Task<string> AskAsync(string request)
        {
            var connection = new Connection(request);
            await _connections.Writer.WriteAsync(connection, TestContext.Current.CancellationToken);
            return await connection.Answer.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Reads as the request of the client; <see cref="Answer"/> is what was written back, once closed.</summary>
    private sealed class Connection(string request) : MemoryStream
    {
        private readonly MemoryStream _sent = new(Encoding.ASCII.GetBytes(request));
        private readonly TaskCompletionSource<string> _answer = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> Answer => _answer.Task;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _sent.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            _answer.TrySetResult(Encoding.ASCII.GetString(ToArray()));
            _sent.Dispose();
            base.Dispose(disposing);
        }
    }
}
