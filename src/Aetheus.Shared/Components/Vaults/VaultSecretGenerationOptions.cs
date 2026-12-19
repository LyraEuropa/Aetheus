// SPDX-License-Identifier: EUPL-1.2
namespace Aetheus.Shared.Components.Vaults;

/// <summary>How the characters of a generated secret are chosen (the « Options… » dialog of the Generate button).</summary>
public enum VaultSecretFormat
{
    /// <summary>Characters drawn from the enabled <see cref="VaultSecretCharacterSets"/>.</summary>
    Characters,

    /// <summary>Lowercase hexadecimal, <c>0-9a-f</c>.</summary>
    Hexadecimal,

    /// <summary>Random bytes in standard base64 (<c>A-Za-z0-9+/</c>), padding kept, so it decodes as it is.</summary>
    Base64,

    /// <summary>Random bytes in URL-safe base64 (<c>A-Za-z0-9-_</c>), without padding.</summary>
    Base64Url
}

/// <summary>The character groups a <see cref="VaultSecretFormat.Characters"/> secret may use.</summary>
[Flags]
public enum VaultSecretCharacterSets
{
    None = 0,
    Lowercase = 1,
    Uppercase = 2,
    Digits = 4,
    Symbols = 8,
    All = Lowercase | Uppercase | Digits | Symbols
}

/// <summary>The refusals of <see cref="VaultSecretGenerationOptions.Validate"/>.</summary>
public enum VaultSecretGenerationError
{
    LengthOutOfRange,
    NoCharacterSet,
    UnknownFormat
}

/// <summary>
/// What to generate. <see cref="Length"/> is a number of <b>characters</b> of the value for the character and
/// hexadecimal formats (two hexadecimal characters are one byte: 64 characters carry 32 bytes), and a number of random
/// <b>bytes</b> for the base64 formats (R-100: 32 bytes give an AES-256 key, whatever the encoding adds). The value has
/// <see cref="EffectiveLength"/> characters. <see cref="Sets"/> is read only for <see cref="VaultSecretFormat.Characters"/>.
/// </summary>
public sealed record VaultSecretGenerationOptions(
    VaultSecretFormat Format = VaultSecretFormat.Characters,
    int Length = VaultSecretGenerationOptions.DefaultLength,
    VaultSecretCharacterSets Sets = VaultSecretCharacterSets.Lowercase | VaultSecretCharacterSets.Uppercase | VaultSecretCharacterSets.Digits)
{
    public const int MinLength = 8;
    public const int MaxLength = 256;
    public const int DefaultLength = 32;

    /// <summary>True when <see cref="Length"/> counts random bytes (the base64 formats) rather than characters.</summary>
    public bool LengthIsBytes => Format is VaultSecretFormat.Base64 or VaultSecretFormat.Base64Url;

    /// <summary>The number of characters the generated value really has. The base64 formats encode <see cref="Length"/>
    /// bytes: the standard form, padded, takes 4 characters per started group of 3 bytes (32 bytes give 44 characters),
    /// the URL form, unpadded, only the characters that carry bits (32 bytes give 43). Every other format keeps
    /// <see cref="Length"/>.</summary>
    public int EffectiveLength => Format switch
    {
        VaultSecretFormat.Base64 => (Length + 2) / 3 * 4,
        VaultSecretFormat.Base64Url => (Length * 4 + 2) / 3,
        _ => Length
    };

    /// <summary>Why these options cannot generate, or null when they can.</summary>
    public VaultSecretGenerationError? Validate()
    {
        if (Length is < MinLength or > MaxLength) return VaultSecretGenerationError.LengthOutOfRange;
        if (!Enum.IsDefined(Format)) return VaultSecretGenerationError.UnknownFormat;
        if (Format == VaultSecretFormat.Characters && (Sets & VaultSecretCharacterSets.All) == VaultSecretCharacterSets.None)
            return VaultSecretGenerationError.NoCharacterSet;
        return null;
    }
}
