// SPDX-License-Identifier: EUPL-1.2
using Aetheus.Front.Components.Vaults;

namespace Aetheus.Front.Tests.Pages;

/// <summary>The « Autres façons de générer » menu of the Generate button: each entry produces what its label says.</summary>
public class SecretGenerationChoicesTests
{
    [Fact]
    public void Choices_AreTheExpectedEntries_InOrder()
    {
        Assert.Equal(
            ["SecretGenerateCharacters32", "SecretGenerateCharacters64", "SecretGenerateHex32Bytes", "SecretGenerateAes256Key"],
            SecretGenerationChoices.All.Select(choice => choice.LabelKey));
    }

    /// <summary>R-100: « Clé AES-256 (32 octets, base64) » is the standard base64 of exactly 32 random bytes, padding kept.</summary>
    [Fact]
    public void Aes256KeyChoice_IsTheBase64OfExactly32Bytes()
    {
        var choice = SecretGenerationChoices.All.Single(choice => choice.LabelKey == "SecretGenerateAes256Key");

        var first = choice.Generate();
        Assert.Matches("^[A-Za-z0-9+/]{43}=$", first);
        Assert.Equal(32, Convert.FromBase64String(first).Length);
        Assert.NotEqual(first, choice.Generate());
    }
}
