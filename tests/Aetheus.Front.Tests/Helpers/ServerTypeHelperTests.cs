// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Tests;

public class ServerTypeHelperTests
{
    [Theory]
    [InlineData(ServerType.Normal, "dns")]
    [InlineData(ServerType.Build, "build")]
    [InlineData(ServerType.Docker, "inventory_2")]
    public void GetIcon_ReturnsExpectedIcon(ServerType type, string expectedIcon)
    {
        Assert.Equal(expectedIcon, ServerTypeHelper.GetIcon(type));
    }

    [Fact]
    public void GetIcon_UnknownType_ReturnsDns()
    {
        Assert.Equal("dns", ServerTypeHelper.GetIcon((ServerType)999));
    }

    [Theory]
    [InlineData(ServerType.Normal, LyraTone.Accent)]
    [InlineData(ServerType.Build, LyraTone.Warning)]
    [InlineData(ServerType.Docker, LyraTone.Neutral)]
    public void GetBadgeStyle_ReturnsExpectedStyle(ServerType type, LyraTone expected)
    {
        Assert.Equal(expected, ServerTypeHelper.GetBadgeStyle(type));
    }

    [Fact]
    public void GetBadgeStyle_UnknownType_ReturnsLight()
    {
        Assert.Equal(LyraTone.Neutral, ServerTypeHelper.GetBadgeStyle((ServerType)999));
    }
}
