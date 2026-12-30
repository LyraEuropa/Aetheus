// SPDX-License-Identifier: EUPL-1.2
using System.Reflection;
using Aetheus.Front.Components.Environments;

namespace Aetheus.Front.Tests.Pages;

public class EnvironmentEditMethodTests
{
    [Theory]
    [InlineData(EnvironmentType.Production, LyraTone.Danger)]
    [InlineData(EnvironmentType.Staging, LyraTone.Warning)]
    [InlineData(EnvironmentType.Testing, LyraTone.Accent)]
    [InlineData(EnvironmentType.Development, LyraTone.Success)]
    public void TypeStyle_ReturnsExpected(EnvironmentType type, LyraTone expected)
    {
        var method = typeof(EnvironmentEdit).GetMethod("TypeStyle", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (LyraTone)method.Invoke(null, [type])!;
        Assert.Equal(expected, result);
    }

    [Fact]
    public void TypeStyle_UnknownType_ReturnsSuccess()
    {
        var method = typeof(EnvironmentEdit).GetMethod("TypeStyle", BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (LyraTone)method.Invoke(null, [(EnvironmentType)999])!;
        Assert.Equal(LyraTone.Success, result);
    }
}
