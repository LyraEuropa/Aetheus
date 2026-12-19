// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Back.Components.Pipelines;

namespace Aetheus.Back.Tests.Pipelines;

/// <summary>2026-11-22: the services of a Compose file that run on the host network, literal or interpolated.</summary>
public sealed class ComposeHostNetworkReaderTests
{
    [Fact]
    public void ALiteralHostNetwork_IsFound_WithNoVariable()
    {
        var found = ComposeHostNetworkReader.Find("""
            services:
              front:
                image: nginx
              turn:
                network_mode: "host"
            """);

        Assert.Equal([new ComposeHostNetworkService("turn", null)], found);
    }

    [Theory]
    [InlineData("${TURN_NETWORK_MODE:-host}")]
    [InlineData("${TURN_NETWORK_MODE-host}")]
    [InlineData("'${TURN_NETWORK_MODE:-host}'")]
    public void AnInterpolatedHostNetwork_NamesItsVariable(string mode)
    {
        var found = ComposeHostNetworkReader.Find($"""
            services:
              turn:
                network_mode: {mode}
            """);

        Assert.Equal([new ComposeHostNetworkService("turn", "TURN_NETWORK_MODE")], found);
    }

    [Theory]
    [InlineData("bridge")]
    [InlineData("service:front")]
    [InlineData("${MODE:-bridge}")]
    public void AnotherNetworkMode_IsNotReported(string mode)
    {
        Assert.Empty(ComposeHostNetworkReader.Find($"""
            services:
              turn:
                network_mode: {mode}
            """));
    }

    [Fact]
    public void AFileThatIsNotYaml_ReportsNothing() =>
        Assert.Empty(ComposeHostNetworkReader.Find("services: [unclosed"));

    [Fact]
    public void ACommentedNetworkMode_IsNotReported() =>
        Assert.Empty(ComposeHostNetworkReader.Find("""
            services:
              turn:
                image: coturn/coturn
                # network_mode: host
            """));
}
