// SPDX-License-Identifier: EUPL-1.2
using Bunit;
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Tests.Shared;

/// <summary>AetheusLoader supplies the plane, wording and layout to LE's logo loader, which owns
/// sizing and reduced-motion behaviour.</summary>
public sealed class AetheusLoaderTests : BunitContext
{
    public AetheusLoaderTests() => BunitTestHelper.RegisterServices(this);

    [Fact]
    public void Default_RendersTheOeLogoLoaderWithTheAnimatedPlaneAndTheLoadingWords()
    {
        var cut = Render<AetheusLoader>();

        var loader = cut.FindComponent<LyraLogoLoader>();
        Assert.Equal(LyraControlSize.Medium, loader.Instance.Size);
        Assert.Equal("Loading", loader.Instance.Label);
        Assert.True(loader.Instance.AnimatedMark);

        var root = cut.Find(".lyra-logo-loader");
        Assert.Equal("status", root.GetAttribute("role"));
        Assert.Contains("aetheus-loader", root.ClassList);
        Assert.Contains("aetheus-loader-centered", root.ClassList);
        Assert.Contains("lyra-logo-loader--medium", root.ClassList);
        Assert.Contains("lyra-logo-loader--animated", root.ClassList);

        // The plane is decorative inside LE's hidden mark; the state is said by the visually hidden words.
        // Its motion is the splash's CSS keyframes (app.css), never SMIL, which reduced motion cannot stop.
        var logo = cut.Find(".lyra-logo-loader__mark > svg.aetheus-loader-logo");
        foreach (var part in new[] { ".p-ship", ".p-drift", ".p-roll", ".p-jet" })
            Assert.NotEmpty(logo.QuerySelectorAll(part));
        Assert.Empty(logo.QuerySelectorAll("animate, animateTransform, animateMotion, set"));
        Assert.Equal("true", cut.Find(".lyra-logo-loader__mark").GetAttribute("aria-hidden"));
        Assert.Equal("Loading", cut.Find(".lyra-logo-loader .lyra-visually-hidden").TextContent);
    }

    [Theory]
    [InlineData(LyraControlSize.Small, "lyra-logo-loader--small")]
    [InlineData(LyraControlSize.Large, "lyra-logo-loader--large")]
    public void Size_IsOesSize(LyraControlSize size, string expectedClass)
    {
        var cut = Render<AetheusLoader>(parameters => parameters.Add(p => p.Size, size));

        Assert.Contains(expectedClass, cut.Find(".lyra-logo-loader").ClassList);
    }

    [Fact]
    public void NotCentered_StaysInlineAndKeepsTheCallersClass()
    {
        var cut = Render<AetheusLoader>(parameters => parameters
            .Add(p => p.Centered, false)
            .Add(p => p.Class, "lyra-u-mb-sm"));

        var root = cut.Find(".lyra-logo-loader");
        Assert.DoesNotContain("aetheus-loader-centered", root.ClassList);
        Assert.Contains("lyra-u-mb-sm", root.ClassList);
    }
}
