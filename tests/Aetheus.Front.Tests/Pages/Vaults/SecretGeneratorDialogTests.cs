// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Vaults;
using Bunit;

namespace Aetheus.Front.Tests.Pages;

/// <summary>R-37: the « Options… » dialog of the Generate button previews a value drawn from the chosen options and hands it
/// back on « Utiliser ».</summary>
public class SecretGeneratorDialogTests : BunitContext
{
    public SecretGeneratorDialogTests()
    {
        BunitTestHelper.RegisterServices(this);
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<SecretGeneratorDialog> cut, string textKey) =>
        cut.FindAll("button").Single(button => button.TextContent.Contains(textKey, StringComparison.Ordinal));

    [Fact]
    public void Opens_WithAPreviewOf32LettersAndDigits()
    {
        var cut = Render<SecretGeneratorDialog>();

        Assert.Matches("^[A-Za-z0-9]{32}$", ExtractValue(cut));
        Assert.False(Button(cut, "SecretGeneratorUse").HasAttribute("disabled"));
    }

    [Fact]
    public void Regenerate_DrawsAnotherValue()
    {
        var cut = Render<SecretGeneratorDialog>();
        var first = ExtractValue(cut);

        Button(cut, "SecretGeneratorRegenerate").Click();

        Assert.NotEqual(first, ExtractValue(cut));
    }

    [Fact]
    public void ChangingTheLength_RedrawsThePreviewAtThatLength()
    {
        var cut = Render<SecretGeneratorDialog>();

        cut.Find("#secret-generator-length").Change("64");

        Assert.Equal(64, ExtractValue(cut).Length);
    }

    [Fact]
    public void Symbols_AreOffByDefault_AndAppearOnceEnabled()
    {
        var cut = Render<SecretGeneratorDialog>();
        Assert.Matches("^[A-Za-z0-9]+$", ExtractValue(cut));

        cut.Find("#secret-generator-symbols").Change(true);

        Assert.Matches("[^A-Za-z0-9]", ExtractValue(cut));
    }

    /// <summary>At least one character set is required: with none, no value is drawn, the reason is said and « Utiliser » is off.</summary>
    [Fact]
    public void WithNoCharacterSet_HasNoPreview_AndUseIsDisabled()
    {
        var cut = Render<SecretGeneratorDialog>();

        cut.Find("#secret-generator-lowercase").Change(false);
        cut.Find("#secret-generator-uppercase").Change(false);
        cut.Find("#secret-generator-digits").Change(false);

        Assert.Equal(string.Empty, ExtractValue(cut));
        Assert.Contains("SecretGeneratorNoCharacterSet", cut.Markup, StringComparison.Ordinal);
        Assert.True(Button(cut, "SecretGeneratorUse").HasAttribute("disabled"));
        Assert.True(Button(cut, "SecretGeneratorRegenerate").HasAttribute("disabled"));
    }

    [Fact]
    public void LengthField_CarriesTheBounds()
    {
        var cut = Render<SecretGeneratorDialog>();

        var length = cut.Find("#secret-generator-length");

        Assert.Equal("8", length.GetAttribute("min"));
        Assert.Equal("256", length.GetAttribute("max"));
    }

    [Fact]
    public void ThereIsOneMainAction()
    {
        var cut = Render<SecretGeneratorDialog>();

        Assert.Single(cut.FindAll("button.lyra-button--primary, button[class*='lyra-button--primary']"));
    }

    /// <summary>R-100: a base64 length counts random bytes, so the preview decodes to exactly that many (32 bytes, an AES-256
    /// key, give 44 standard characters ending with =). The label and the « ? » help of the length say so.</summary>
    [Theory]
    [InlineData("SecretGeneratorFormatBase64", "32", 44, 32, "SecretGeneratorLengthHelpBase64")]
    [InlineData("SecretGeneratorFormatBase64", "33", 44, 33, "SecretGeneratorLengthHelpBase64")]
    [InlineData("SecretGeneratorFormatBase64Url", "32", 43, 32, "SecretGeneratorLengthHelpBase64Url")]
    [InlineData("SecretGeneratorFormatBase64Url", "34", 46, 34, "SecretGeneratorLengthHelpBase64Url")]
    public void Base64Formats_CountBytes_AndThePreviewDecodesToThem(string formatKey, string requested, int expectedCharacters, int expectedBytes, string helpKey)
    {
        var cut = Render<SecretGeneratorDialog>();
        Assert.DoesNotContain("SecretGeneratorLengthBytes", cut.Markup, StringComparison.Ordinal);

        cut.FindAll("*").First(element => element.Children.Length == 0 && element.TextContent.Trim() == formatKey).Click();
        cut.Find("#secret-generator-length").Change(requested);

        var value = ExtractValue(cut);
        Assert.Equal(expectedCharacters, value.Length);
        var bytes = formatKey.EndsWith("Url", StringComparison.Ordinal)
            ? System.Buffers.Text.Base64Url.DecodeFromChars(value)
            : Convert.FromBase64String(value);
        Assert.Equal(expectedBytes, bytes.Length);
        Assert.Contains(helpKey, cut.Markup, StringComparison.Ordinal);
        Assert.Contains("SecretGeneratorLengthBytes", cut.Markup, StringComparison.Ordinal);
    }

    // The code block draws its text inside the element; the title is a separate node.
    private static string ExtractValue(IRenderedComponent<SecretGeneratorDialog> cut) =>
        cut.Find("#secret-generator-preview pre, #secret-generator-preview code").TextContent.Trim();
}
