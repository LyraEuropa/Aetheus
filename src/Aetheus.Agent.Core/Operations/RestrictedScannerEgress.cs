// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The only way out of a networked scanner. The scanner reads hostile input, so its container sits on a Docker network of
/// its own, <c>--internal</c>, which routes to no other network: not the internet, not the other containers. Its way out is
/// this relay, which wants the secret of the scan and connects to the audited destinations only.
/// <para>
/// On Linux the relay listens on the gateway of that network, an address of the host itself. On Windows that address
/// belongs to Docker Desktop's virtual machine: the relay listens on the loopback, never on an address the local network
/// can reach, and <see cref="ScannerEgressForwarder"/> carries the connections to it.
/// </para>
/// </summary>
internal sealed class RestrictedScannerEgress : IAsyncDisposable
{
    internal const string ProxyUserName = "aetheus";
    private readonly IScannerProcessRunner _runner;
    private readonly Func<string, TaskLogLevel, Task> _onOutput;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly IScannerRelayListener _listener;
    private readonly IReadOnlyDictionary<Destination, IReadOnlyList<IPAddress>> _destinations;
    private readonly string _proxyAuthorization;
    private readonly string? _forwarderName;
    private readonly Task _acceptLoop;

    private RestrictedScannerEgress(
        string networkName,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        IScannerRelayListener listener,
        IReadOnlyDictionary<Destination, IReadOnlyList<IPAddress>> destinations,
        string proxySecret,
        IPAddress proxyAddress,
        string? forwarderName)
    {
        NetworkName = networkName;
        _runner = runner;
        _onOutput = onOutput;
        _listener = listener;
        _destinations = destinations;
        ProxyPort = listener.Port;
        ProxyHost = proxyAddress.ToString();
        _forwarderName = forwarderName;
        ProxyPassword = proxySecret;
        ProxyUrl = $"http://{ProxyUserName}:{proxySecret}@{FormatHost(ProxyHost)}:{ProxyPort}";
        _proxyAuthorization = "Basic " + Convert.ToBase64String(
            Encoding.ASCII.GetBytes($"{ProxyUserName}:{proxySecret}"));
        _acceptLoop = AcceptLoopAsync(_cancellation.Token);
    }

    public string NetworkName { get; }
    public string ProxyHost { get; }
    public int ProxyPort { get; }
    internal string ProxyPassword { get; }
    public string ProxyUrl { get; }

    public static async Task<RestrictedScannerEgress?> StartAsync(
        ScannerManifestEntry scanner,
        IReadOnlyDictionary<string, string> envVars,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct,
        bool? isWindowsHost = null,
        Func<IPAddress, IScannerRelayListener>? listen = null)
    {
        if (!string.Equals(scanner.Execution, "container", StringComparison.Ordinal)
            || string.Equals(scanner.Network, "none", StringComparison.Ordinal))
            return null;

        var requested = new Dictionary<Destination, bool>();
        foreach (var host in scanner.AllowedDestinations ?? [])
        {
            var normalized = NormalizeHost(host);
            if (normalized is not null) requested[new Destination(normalized, 443)] = false;
        }
        var trustedDastTarget = string.Equals(
                Value(envVars, "AETHEUS_SCANNER_TARGET_TRUSTED"), "true", StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                Value(envVars, "AETHEUS_SCANNER_TARGET_CLASSIFICATION"), "ephemeral", StringComparison.Ordinal);
        AddUriDestination(
            requested, Value(envVars, "AETHEUS_SCANNER_TARGET_URL"), trustedDastTarget);
        foreach (var specification in ScannerApiSpecifications.Read(envVars))
            AddUriDestination(requested, specification, trustedDastTarget);
        if (requested.Count == 0)
            throw new IOException("Networked scanner has no audited destination allowlist.");

        var destinations = new Dictionary<Destination, IReadOnlyList<IPAddress>>();
        foreach (var item in requested)
            destinations[item.Key] = await ResolveAndValidateAsync(item.Key, item.Value, ct).ConfigureAwait(false);

        var networkName = $"aetheus-scan-net-{Guid.NewGuid():N}";
        var create = Process("docker", "network", "create", "--internal", "--label", "aetheus.scan=true", networkName);
        var result = await runner.RunAsync(create, 30, onOutput, ct).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.TimedOut)
            throw new IOException("Restricted scanner network creation failed.");
        try
        {
            listen ??= ScannerRelayListener.Start;
            var proxySecret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            if (isWindowsHost ?? OperatingSystem.IsWindows())
                return await StartBehindForwarderAsync(
                    networkName, runner, onOutput, destinations, proxySecret, listen, ct).ConfigureAwait(false);
            var gateway = await InspectGatewayAsync(networkName, runner, onOutput, ct).ConfigureAwait(false);
            return new RestrictedScannerEgress(
                networkName, runner, onOutput, listen(gateway), destinations, proxySecret, gateway, forwarderName: null);
        }
        catch
        {
            await runner.RunAsync(
                Process("docker", "network", "rm", networkName), 30, onOutput, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The relay on the loopback of Windows, reached through the forwarder and proven reachable before the scanner
    /// starts. On a failure the listener and the forwarder are gone; the caller removes the network.</summary>
    private static async Task<RestrictedScannerEgress> StartBehindForwarderAsync(
        string networkName,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        IReadOnlyDictionary<Destination, IReadOnlyList<IPAddress>> destinations,
        string proxySecret,
        Func<IPAddress, IScannerRelayListener> listen,
        CancellationToken ct)
    {
        var forwarderName = ScannerEgressForwarder.NewName();
        var listener = listen(IPAddress.Loopback);
        RestrictedScannerEgress? egress = null;
        try
        {
            var address = await ScannerEgressForwarder.StartAsync(
                forwarderName, networkName, listener.Port, runner, onOutput, ct).ConfigureAwait(false);
            egress = new RestrictedScannerEgress(
                networkName, runner, onOutput, listener, destinations, proxySecret, address, forwarderName);
            await ScannerEgressForwarder.ProbeAsync(forwarderName, address, listener.Port, runner, onOutput, ct).ConfigureAwait(false);
            return egress;
        }
        catch
        {
            if (egress is not null) await egress.StopRelayAsync().ConfigureAwait(false);
            else listener.Stop();
            await ScannerEgressForwarder.RemoveAsync(forwarderName, runner, onOutput).ConfigureAwait(false);
            egress?._cancellation.Dispose();
            throw;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Stream client;
            try
            {
                client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ct.IsCancellationRequested
                && ex is OperationCanceledException or ObjectDisposedException)
            {
                // DisposeAsync cancelled the token and stopped the listener: the loop ends with it.
                break;
            }
            _ = HandleClientAsync(client, ct);
        }
    }

    private async Task HandleClientAsync(Stream client, CancellationToken ct)
    {
        await using (client.ConfigureAwait(false))
        {
            await ServeAsync(
                client,
                _proxyAuthorization,
                AllowedAddress,
                (admitted, token) => RelayAsync(client, admitted.Request, admitted.Address, token),
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>Relays one client connection when <see cref="AdmitAsync"/> lets its request through;
    /// <paramref name="relay"/> is <see cref="RelayAsync"/> outside tests.</summary>
    internal static async Task ServeAsync(
        Stream clientStream,
        string proxyAuthorization,
        Func<string, int, IPAddress?> allowedAddress,
        Func<AdmittedRequest, CancellationToken, Task> relay,
        CancellationToken ct)
    {
        if (await AdmitAsync(clientStream, proxyAuthorization, allowedAddress, ct).ConfigureAwait(false)
            is { } admitted)
            await relay(admitted, ct).ConfigureAwait(false);
    }

    /// <summary>A proxy request the egress lets through, and the audited address it goes to.</summary>
    internal sealed record AdmittedRequest(ProxyRequest Request, IPAddress Address);

    /// <summary>
    /// Reads one proxy request header from <paramref name="clientStream"/> and decides whether it may pass:
    /// it must carry <paramref name="proxyAuthorization"/> (otherwise a 407 is written back) and name a
    /// destination <paramref name="allowedAddress"/> knows. <c>null</c> closes the connection.
    /// </summary>
    internal static async Task<AdmittedRequest?> AdmitAsync(
        Stream clientStream,
        string proxyAuthorization,
        Func<string, int, IPAddress?> allowedAddress,
        CancellationToken ct)
    {
        var header = await ReadHeaderAsync(clientStream, ct).ConfigureAwait(false);
        if (header is null) return null;
        if (!HasValidProxyAuthorization(header, proxyAuthorization))
        {
            await clientStream.WriteAsync(
                "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"Aetheus\"\r\nConnection: close\r\n\r\n"u8.ToArray(),
                ct).ConfigureAwait(false);
            return null;
        }

        return TryParseProxyRequest(header) is { } request && allowedAddress(request.Host, request.Port) is { } address
            ? new AdmittedRequest(request, address)
            : null;
    }

    private IPAddress? AllowedAddress(string host, int port) =>
        _destinations.TryGetValue(new Destination(host, port), out var addresses) && addresses.Count > 0
            ? addresses[0]
            : null;

    /// <summary>A proxied request: a CONNECT tunnel, or a plain-HTTP request whose absolute target is
    /// rewritten to its path for the upstream.</summary>
    internal sealed record ProxyRequest(bool Connect, string Host, int Port, string Header);

    /// <summary>The destination of a proxy request header, or <c>null</c> for anything that is neither a
    /// CONNECT nor an absolute <c>http://</c> request.</summary>
    internal static ProxyRequest? TryParseProxyRequest(string header)
    {
        var firstLineEnd = header.IndexOf("\r\n", StringComparison.Ordinal);
        if (firstLineEnd <= 0) return null;
        var parts = header[..firstLineEnd].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3) return null;

        if (string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
        {
            var (host, port) = ParseAuthority(parts[1], 443);
            return new ProxyRequest(true, DestinationHost(host), port, header);
        }
        if (!Uri.TryCreate(parts[1], UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp)
            return null;
        parts[1] = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
        return new ProxyRequest(
            false, DestinationHost(uri.Host), uri.IsDefaultPort ? 80 : uri.Port, string.Join(' ', parts) + header[firstLineEnd..]);
    }

    private static string DestinationHost(string host) => host.TrimEnd('.').ToLowerInvariant();

    private static async Task RelayAsync(Stream clientStream, ProxyRequest request, IPAddress address, CancellationToken ct)
    {
        using var upstream = new TcpClient(address.AddressFamily);
        await upstream.ConnectAsync(address, request.Port, ct).ConfigureAwait(false);
        upstream.NoDelay = true;
        var upstreamStream = upstream.GetStream();
        var greeting = request.Connect
            ? "HTTP/1.1 200 Connection Established\r\nConnection: keep-alive\r\n\r\n"u8.ToArray()
            : Encoding.ASCII.GetBytes(RemoveProxyAuthorization(request.Header));
        await (request.Connect ? clientStream : upstreamStream).WriteAsync(greeting, ct).ConfigureAwait(false);

        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upstreamCopy = clientStream.CopyToAsync(upstreamStream, relayCancellation.Token);
        var downstreamCopy = upstreamStream.CopyToAsync(clientStream, relayCancellation.Token);
        await Task.WhenAny(upstreamCopy, downstreamCopy).ConfigureAwait(false);
        await relayCancellation.CancelAsync().ConfigureAwait(false);
    }

    private static bool HasValidProxyAuthorization(string header, string proxyAuthorization)
    {
        foreach (var line in header.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            const string prefix = "Proxy-Authorization:";
            if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(line[prefix.Length..].Trim()),
                    Encoding.ASCII.GetBytes(proxyAuthorization));
        }
        return false;
    }

    private static string RemoveProxyAuthorization(string header) =>
        string.Join("\r\n", header.Split("\r\n")
            .Where(line => !line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)));

    private static Task<IPAddress> InspectGatewayAsync(
        string networkName,
        IScannerProcessRunner runner,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct) =>
        DockerAddressInspection.ReadAsync(
            Process("docker", "network", "inspect", "--format", "{{(index .IPAM.Config 0).Gateway}}", networkName),
            "Restricted scanner network gateway inspection failed.", runner, onOutput, ct);

    private static async Task<IReadOnlyList<IPAddress>> ResolveAndValidateAsync(
        Destination destination,
        bool allowPrivate,
        CancellationToken ct)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(destination.Host, out var literal))
            addresses = [literal];
        else
            addresses = await Dns.GetHostAddressesAsync(destination.Host, ct).ConfigureAwait(false);
        var validated = addresses
            .Where(address => allowPrivate || !IsPrivateOrSpecial(address))
            .Distinct()
            .ToList();
        if (validated.Count == 0)
            throw new IOException(
                $"Scanner destination '{destination.Host}:{destination.Port}' resolves only to a private or special address.");
        return validated;
    }

    internal static bool IsPrivateOrSpecial(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
            var bytes = address.GetAddressBytes();
            return (bytes[0] & 0xfe) == 0xfc;
        }
        var octets = address.GetAddressBytes();
        return octets[0] == 0
            || octets[0] == 10
            || octets[0] == 127
            || octets[0] == 169 && octets[1] == 254
            || octets[0] == 172 && octets[1] is >= 16 and <= 31
            || octets[0] == 192 && octets[1] == 168
            || octets[0] >= 224;
    }

    internal static async Task<string?> ReadHeaderAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(1024);
        var buffer = new byte[1];
        while (bytes.Count < 32_768)
        {
            if (await stream.ReadAsync(buffer, ct).ConfigureAwait(false) == 0) return null;
            bytes.Add(buffer[0]);
            var count = bytes.Count;
            if (count >= 4 && bytes[count - 4] == '\r' && bytes[count - 3] == '\n'
                && bytes[count - 2] == '\r' && bytes[count - 1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
        return null;
    }

    private static (string Host, int Port) ParseAuthority(string authority, int defaultPort)
    {
        if (Uri.TryCreate($"https://{authority}", UriKind.Absolute, out var uri))
            return (uri.Host, uri.IsDefaultPort ? defaultPort : uri.Port);
        return (string.Empty, defaultPort);
    }

    private static void AddUriDestination(
        IDictionary<Destination, bool> destinations,
        string? value,
        bool allowPrivate)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return;
        var port = uri.IsDefaultPort
            ? uri.Scheme == Uri.UriSchemeHttp ? 80 : 443
            : uri.Port;
        destinations[new Destination(uri.Host.TrimEnd('.').ToLowerInvariant(), port)] = allowPrivate;
    }

    private static string? NormalizeHost(string value) =>
        Uri.CheckHostName(value.TrimEnd('.')) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6
            ? value.TrimEnd('.').ToLowerInvariant() : null;

    private static string FormatHost(string host) =>
        host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host;

    private static string? Value(IReadOnlyDictionary<string, string> env, string key) =>
        env.TryGetValue(key, out var value) ? value : null;

    private static System.Diagnostics.ProcessStartInfo Process(string executable, params string[] arguments)
    {
        var process = new System.Diagnostics.ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) process.ArgumentList.Add(argument);
        return process;
    }

    private async Task StopRelayAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        // The accept loop ends normally once the token is cancelled (AcceptLoopAsync), so any fault it
        // still carries is a real one and propagates.
        await _acceptLoop.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopRelayAsync().ConfigureAwait(false);
        // Before the network, which Docker keeps as long as a container is on it.
        var forwarderRemoved = _forwarderName is null
            || await ScannerEgressForwarder.RemoveAsync(_forwarderName, _runner, _onOutput).ConfigureAwait(false);
        var removed = await _runner.RunAsync(Process("docker", "network", "rm", NetworkName), 30,
            _onOutput, CancellationToken.None).ConfigureAwait(false);
        if (removed.ExitCode != 0 || removed.TimedOut)
            throw new IOException($"Restricted scanner network cleanup failed for {NetworkName}.");
        if (!forwarderRemoved)
            throw new IOException($"Restricted scanner egress forwarder cleanup failed for {_forwarderName}.");
        _cancellation.Dispose();
    }

    private readonly record struct Destination(string Host, int Port);
}
