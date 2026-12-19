// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Sockets;

namespace Aetheus.Back.Components.Shared;

/// <summary>
/// Shared SSRF guard for webhook outbound traffic. Used both at submission-time validation
/// (WebhookService) and at connect-time (SocketsHttpHandler.ConnectCallback) to defeat
/// DNS-rebinding TOCTOU between the validation and the actual TCP connect.
/// </summary>
public static class WebhookSsrfGuard
{
    public static bool IsForbiddenAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
            return IsForbiddenIpv4(address.GetAddressBytes());
        // An IPv6 address that embeds an IPv4 one (NAT64, 6to4, IPv4-mapped or -compatible) is judged
        // by the IPv4 rules on the embedded address; Teredo and NAT64 local-use are refused whole.
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return IsForbiddenIpv6(address);

        return false;
    }

    /// <summary>The forbidden IPv4 ranges as network and mask: private (10/8, 172.16/12, 192.168/16),
    /// link-local (169.254/16), carrier-grade NAT (100.64/10), IETF protocol (192.0.0/24), benchmarking
    /// (198.18/15), "this network" (0/8), and multicast plus reserved (224/3).</summary>
    private static readonly (uint Network, uint Mask)[] ForbiddenIpv4Ranges =
    [
        Range(10, 0, 0, 8), Range(172, 16, 0, 12), Range(192, 168, 0, 16), Range(169, 254, 0, 16),
        Range(100, 64, 0, 10), Range(192, 0, 0, 24), Range(198, 18, 0, 15), Range(0, 0, 0, 8), Range(224, 0, 0, 3)
    ];

    private static (uint Network, uint Mask) Range(byte a, byte b, byte c, int prefixBits) =>
        (((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8), uint.MaxValue << (32 - prefixBits));

    private static bool IsForbiddenIpv4(byte[] bytes)
    {
        var value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        return ForbiddenIpv4Ranges.Any(range => (value & range.Mask) == range.Network);
    }

    private static bool IsForbiddenIpv6(IPAddress address)
    {
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
            return true;
        if (IPAddress.IPv6Any.Equals(address) || IPAddress.IPv6Loopback.Equals(address))
            return true;
        var bytes = address.GetAddressBytes();
        if ((bytes[0] & 0xfe) == 0xfc)
            return true;
        if (IsTeredo(bytes) || IsNat64LocalUse(bytes))
            return true;
        var embedded = EmbeddedIpv4(address, bytes);
        return embedded is not null && IsForbiddenAddress(embedded);
    }

    // Teredo 2001::/32: the client IPv4 is XOR-obfuscated and the server IPv4 is a relay, so no single
    // embedded address can be judged; the whole range is refused.
    private static bool IsTeredo(byte[] b) => b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0;

    // NAT64 local-use 64:ff9b:1::/48 (RFC 8215): the operator picks the prefix length, so the position
    // of the embedded IPv4 is unknown; the whole range is refused.
    private static bool IsNat64LocalUse(byte[] b) =>
        b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4] == 0x00 && b[5] == 0x01;

    /// <summary>The IPv4 address carried by an IPv6 address in a range that embeds one: IPv4-mapped
    /// ::ffff:0:0/96, IPv4-compatible ::/96, NAT64 well-known 64:ff9b::/96 (RFC 6052) and 6to4 2002::/16
    /// (RFC 3056). Null for any other IPv6 address.</summary>
    private static IPAddress? EmbeddedIpv4(IPAddress address, byte[] b)
    {
        if (address.IsIPv4MappedToIPv6)
            return address.MapToIPv4();
        if (b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
            return new IPAddress(b.AsSpan(12, 4));
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0)
            return new IPAddress(b.AsSpan(12, 4));
        if (b[0] == 0x20 && b[1] == 0x02)
            return new IPAddress(b.AsSpan(2, 4));
        return null;
    }
}
