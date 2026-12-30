// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Sockets;

namespace Aetheus.Agent.Core.Operations;

/// <summary>Where the egress relay takes its connections: one address of the host, never all of them.</summary>
internal interface IScannerRelayListener
{
    int Port { get; }
    Task<Stream> AcceptAsync(CancellationToken ct);
    void Stop();
}

/// <summary>The relay's TCP socket, on a free port of the one address it is given.</summary>
internal sealed class ScannerRelayListener : IScannerRelayListener
{
    private readonly TcpListener _listener;

    private ScannerRelayListener(TcpListener listener) => _listener = listener;

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public static IScannerRelayListener Start(IPAddress address)
    {
        var listener = new TcpListener(address, 0);
        // On Windows another program could otherwise bind the same port and receive the credentials of the scan.
        if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
        listener.Start(32);
        return new ScannerRelayListener(listener);
    }

    public async Task<Stream> AcceptAsync(CancellationToken ct)
    {
        var socket = await _listener.AcceptSocketAsync(ct).ConfigureAwait(false);
        socket.NoDelay = true;
        return new NetworkStream(socket, ownsSocket: true);
    }

    public void Stop() => _listener.Stop();
}
