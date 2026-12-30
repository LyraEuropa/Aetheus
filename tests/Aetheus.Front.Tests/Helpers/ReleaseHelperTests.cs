// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Tests;

public class ReleaseHelperTests
{
    [Theory]
    [InlineData(ReleaseStatus.Detected, LyraTone.Accent)]
    [InlineData(ReleaseStatus.Building, LyraTone.Warning)]
    [InlineData(ReleaseStatus.Published, LyraTone.Success)]
    [InlineData(ReleaseStatus.Failed, LyraTone.Danger)]
    [InlineData(ReleaseStatus.RolledBack, LyraTone.Neutral)]
    [InlineData(ReleaseStatus.Promoted, LyraTone.Accent)]
    [InlineData(ReleaseStatus.Superseded, LyraTone.Neutral)]
    public void GetReleaseBadge_ReturnsCorrectStyle(ReleaseStatus status, LyraTone expected)
    {
        Assert.Equal(expected, ReleaseHelper.GetReleaseBadge(status));
    }

    [Fact]
    public void GetReleaseBadge_UnknownStatus_ReturnsLight()
    {
        Assert.Equal(LyraTone.Neutral, ReleaseHelper.GetReleaseBadge((ReleaseStatus)999));
    }
}
