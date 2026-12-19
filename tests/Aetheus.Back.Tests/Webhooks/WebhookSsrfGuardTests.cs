// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using Aetheus.Back.Components.Shared;

namespace Aetheus.Back.Tests.Webhooks;

public class WebhookSsrfGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    public void Loopback_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    public void PrivateClassA_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    public void PrivateClassB_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void PrivateClassB_BelowRange_IsAllowed()
    {
        Assert.False(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("172.15.0.1")));
    }

    [Theory]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.1.1")]
    public void PrivateClassC_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("169.254.0.1")]
    [InlineData("169.254.169.254")]
    public void LinkLocal_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.254")]
    [InlineData("192.0.0.1")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.254")]
    public void NonPublicInfrastructureRanges_AreForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    public void ZeroNetwork_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("224.0.0.1")]
    [InlineData("239.255.255.255")]
    [InlineData("255.255.255.255")]
    public void Multicast_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("203.0.113.1")]
    public void PublicIPv4_IsAllowed(string ip)
    {
        Assert.False(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void IPv6Loopback_IsForbidden()
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.IPv6Loopback));
    }

    [Fact]
    public void IPv6Any_IsForbidden()
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.IPv6Any));
    }

    [Fact]
    public void IPv6LinkLocal_IsForbidden()
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("fe80::1")));
    }

    [Fact]
    public void IPv6UniqueLocal_IsForbidden()
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("fc00::1")));
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("fd00::1")));
    }

    [Fact]
    public void IPv4MappedToIPv6_PrivateRange_IsForbidden()
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("::ffff:10.0.0.1")));
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("::ffff:192.168.1.1")));
    }

    [Fact]
    public void IPv4MappedToIPv6_PublicRange_IsAllowed()
    {
        Assert.False(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("::ffff:8.8.8.8")));
    }

    [Fact]
    public void IPv6PublicAddress_IsAllowed()
    {
        Assert.False(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("2001:db8::1")));
    }

    [Theory]
    [InlineData("64:ff9b::7f00:1")]      // NAT64 well-known prefix, 127.0.0.1
    [InlineData("64:ff9b::a00:1")]       // NAT64 well-known prefix, 10.0.0.1
    [InlineData("64:ff9b::a9fe:a9fe")]   // NAT64 well-known prefix, 169.254.169.254
    [InlineData("2002:c0a8:0101::")]     // 6to4, 192.168.1.1
    [InlineData("2002:7f00:1::1")]       // 6to4, 127.0.0.1
    [InlineData("::127.0.0.1")]          // IPv4-compatible, 127.0.0.1
    [InlineData("::10.0.0.1")]           // IPv4-compatible, 10.0.0.1
    [InlineData("::ffff:127.0.0.1")]     // IPv4-mapped, 127.0.0.1
    public void IPv6EmbeddingForbiddenIPv4_IsForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("64:ff9b:1::808:808")]   // NAT64 local-use prefix: operator-defined layout, refused whole
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")] // Teredo: obfuscated client address, refused whole
    [InlineData("2001::1")]
    public void IPv6RangesWithoutMeaningfulIPv4Extraction_AreForbidden(string ip)
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Theory]
    [InlineData("64:ff9b::808:808")]     // NAT64 well-known prefix, 8.8.8.8
    [InlineData("2002:808:808::1")]      // 6to4, 8.8.8.8
    public void IPv6EmbeddingPublicIPv4_IsAllowed(string ip)
    {
        Assert.False(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public void IPv6Multicast_IsForbidden()
    {
        Assert.True(WebhookSsrfGuard.IsForbiddenAddress(IPAddress.Parse("ff02::1")));
    }
}
