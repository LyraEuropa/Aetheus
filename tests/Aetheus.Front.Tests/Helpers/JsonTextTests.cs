// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Front.Tests.Helpers;

/// <summary>Text that may or may not be JSON (audit details, log attributes) is read without throwing.</summary>
public class JsonTextTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{\"open\":")]
    [InlineData("Deployed v1.2 {broken}")]
    public void TryParse_TextThatIsNotJson_ReturnsFalse_WithNoDocument(string? text)
    {
        Assert.False(JsonText.TryParse(text, out var document));
        Assert.Null(document);
    }

    [Fact]
    public void TryParse_JsonText_ReturnsTheDocument()
    {
        Assert.True(JsonText.TryParse("{\"StatusCode\":\"200\",\"Items\":[1,2]}", out var document));
        using (document)
        {
            Assert.Equal("200", document.RootElement.GetProperty("StatusCode").GetString());
            Assert.Equal(2, document.RootElement.GetProperty("Items").GetArrayLength());
        }
    }
}
