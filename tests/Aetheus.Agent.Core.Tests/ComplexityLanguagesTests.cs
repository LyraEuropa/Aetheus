// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Agent.Core.Operations;

namespace Aetheus.Agent.Core.Tests;

public sealed class ComplexityLanguagesTests
{
    [Fact]
    public void Unset_MeasuresCSharpAlone_AsBefore()
    {
        Assert.True(PipelineQualityPublisher.TryParseLanguages(null, out var csharp, out var indented));
        Assert.True(csharp);
        Assert.Empty(indented);
    }

    [Theory]
    [InlineData("gdscript,python", false, new[] { IndentedLanguage.GdScript, IndentedLanguage.Python })]
    [InlineData(" Python , csharp ", true, new[] { IndentedLanguage.Python })]
    [InlineData("gdscript,gdscript", false, new[] { IndentedLanguage.GdScript })]
    public void Listed_MeasuresExactlyThoseLanguages(string value, bool expectedCSharp, IndentedLanguage[] expected)
    {
        Assert.True(PipelineQualityPublisher.TryParseLanguages(value, out var csharp, out var indented));
        Assert.Equal(expectedCSharp, csharp);
        Assert.Equal(expected, indented);
    }

    [Theory]
    [InlineData("rust")]
    [InlineData("gdscript,lua")]
    [InlineData(",")]
    public void UnknownOrEmptyList_IsRefused(string value) =>
        Assert.False(PipelineQualityPublisher.TryParseLanguages(value, out _, out _));
}
