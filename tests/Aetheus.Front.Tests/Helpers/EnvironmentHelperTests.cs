// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Tests.Helpers;

public class EnvironmentHelperTests
{
    [Theory]
    [InlineData(EnvironmentType.Production, LyraTone.Danger)]
    [InlineData(EnvironmentType.Staging, LyraTone.Warning)]
    [InlineData(EnvironmentType.Testing, LyraTone.Accent)]
    [InlineData(EnvironmentType.Development, LyraTone.Success)]
    public void TypeStyle_ReturnsExpected(EnvironmentType type, LyraTone expected)
    {
        Assert.Equal(expected, EnvironmentHelper.TypeStyle(type));
    }
}
