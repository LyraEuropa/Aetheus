// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Layout;
using Microsoft.Extensions.Configuration;

namespace Aetheus.Front.Tests.Layout;

/// <summary>Kit rule DEPLOY-DEPLOYEDAT: the version of the application menu says when the front was deployed, from
/// <c>App:DeployedAt</c> only; absent or not a moment, there is no tooltip and no error.</summary>
public sealed class DeploymentMomentTests
{
    private static IConfiguration With(string? value) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [DeploymentMoment.SettingKey] = value })
        .Build();

    [Fact]
    public void AnIsoUtcMoment_IsTheDeploymentMoment()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 27, 19, 20, 0, TimeSpan.Zero), DeploymentMoment.Read(With("2026-11-27T19:20:00Z")));
    }

    [Fact]
    public void AMomentWithAnOffset_KeepsItsInstant()
    {
        var read = DeploymentMoment.Read(With("2026-11-27T20:20:00+01:00"));

        Assert.Equal(new DateTimeOffset(2026, 11, 27, 19, 20, 0, TimeSpan.Zero).UtcDateTime, read!.Value.UtcDateTime);
    }

    [Fact]
    public void AMomentWithoutAnOffset_IsReadAsUtc()
    {
        Assert.Equal(TimeSpan.Zero, DeploymentMoment.Read(With("2026-11-27T19:20:00"))!.Value.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not a moment")]
    [InlineData("$(DEPLOYED_AT)")]
    public void NoMoment_GivesNoTooltip(string? value)
    {
        Assert.Null(DeploymentMoment.Read(With(value)));
    }

    [Fact]
    public void AFrontWithoutTheSetting_GivesNoTooltip()
    {
        Assert.Null(DeploymentMoment.Read(new ConfigurationBuilder().Build()));
    }
}
