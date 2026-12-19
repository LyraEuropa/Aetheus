// SPDX-License-Identifier: EUPL-1.2
using System.Buffers.Text;
using System.Security.Cryptography;

namespace Aetheus.Shared.Components.Vaults;

/// <summary>
/// Generates cryptographically secure values for the well-known secret keys the deployment
/// scripts expect. The recipes mirror <c>deploy/remote-deploy/deploy.sh</c> and
/// the <c>prod-deploy-prepare.sh</c> heredoc of <c>.pipeline/aetheus-deploy-prod.yaml</c> byte for byte, so a value generated here is
/// interchangeable with one a deployment generated on the host. An unknown key falls back to
/// the generic profile rather than refusing: a strong random value is always better than a
/// hand-typed one.
/// </summary>
public static class VaultSecretGenerator
{
    /// <summary>How a generated value is encoded once random bytes are drawn.</summary>
    public enum Encoding
    {
        /// <summary>Standard base64, kept verbatim (padding and all).</summary>
        Base64,

        /// <summary>Base64 with <c>/</c>, <c>+</c> and <c>=</c> removed, matching <c>tr -d "/+="</c>.</summary>
        Base64UrlSafeStripped,

        /// <summary>Lowercase hexadecimal, matching <c>openssl rand -hex</c>.</summary>
        Hex
    }

    /// <summary>The recipe for one well-known key: how many random bytes, and how to encode them.</summary>
    public readonly record struct Profile(string Key, int RandomBytes, Encoding Encoding, string Description);

    /// <summary>Applied to any key with no dedicated recipe. 48 bytes is the strongest recipe in use.</summary>
    public static readonly Profile Generic =
        new(string.Empty, 48, Encoding.Base64UrlSafeStripped, "Generic strong secret");

    private static readonly Profile[] KnownProfiles =
    [
        // Generates the 24-byte hexadecimal secret used by #{SECRET_HEX_24}# in
        // deploy/env/prod.env.sample.
        new("DB_PASSWORD", 24, Encoding.Hex, "PostgreSQL password"),
        // head -c 48 /dev/urandom | base64 | tr -d "/+=" (deploy.sh)
        new("JWT_KEY", 48, Encoding.Base64UrlSafeStripped, "JWT signing key"),
        new("ENCRYPTION_KEY", 48, Encoding.Base64UrlSafeStripped, "Data encryption key"),
        // head -c 24 /dev/urandom | base64 (deploy.sh) - padding is part of the value here.
        new("ENCRYPTION_SALT", 24, Encoding.Base64, "Data encryption salt")
    ];

    /// <summary>The keys that have a dedicated recipe, in declaration order.</summary>
    public static IReadOnlyList<Profile> Profiles => KnownProfiles;

    /// <summary>The part of a key name that designates an encryption key (R-100).</summary>
    public const string EncryptionKeyMarker = "ENCRYPTION_KEY";

    /// <summary>
    /// R-100: an AES-256 key, the standard base64 of exactly 32 random bytes (44 characters, padding kept), the form an
    /// application expects when it reads its key with <c>Convert.FromBase64String</c> and checks for 32 bytes. Applied to
    /// any key whose name contains <see cref="EncryptionKeyMarker"/> without being one of the exact <see cref="Profiles"/>
    /// (the exact <c>ENCRYPTION_KEY</c> keeps the deploy.sh recipe); <see cref="ProfileFor"/> answers it under the key's
    /// own name. Also the « Clé AES-256 » choice of the Generate menu.
    /// </summary>
    public static readonly Profile Aes256Key =
        new(EncryptionKeyMarker, 32, Encoding.Base64, "AES-256 key, base64 of 32 bytes");

    /// <summary>
    /// Returns the recipe for <paramref name="key"/>: the exact well-known recipe first, then <see cref="Aes256Key"/>
    /// (under the key's own name) for any other encryption key name, else <see cref="Generic"/>. Matching is
    /// case-insensitive and ignores surrounding whitespace.
    /// </summary>
    public static Profile ProfileFor(string? key)
    {
        var trimmed = key?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return Generic;

        foreach (var profile in KnownProfiles)
            if (string.Equals(profile.Key, trimmed, StringComparison.OrdinalIgnoreCase)) return profile;

        if (trimmed.Contains(EncryptionKeyMarker, StringComparison.OrdinalIgnoreCase))
            return Aes256Key with { Key = trimmed };

        return Generic;
    }

    /// <summary>True when <paramref name="key"/> has a dedicated recipe rather than the generic one.</summary>
    public static bool IsKnownKey(string? key) => ProfileFor(key).Key.Length > 0;

    /// <summary>
    /// Generates a value for <paramref name="key"/> using its recipe. Randomness comes from
    /// <see cref="RandomNumberGenerator"/>, never from <see cref="Random"/>.
    /// </summary>
    public static string Generate(string? key) => Generate(ProfileFor(key));

    /// <summary>Generates a value from an explicit recipe.</summary>
    public static string Generate(Profile profile)
    {
        var bytes = RandomNumberGenerator.GetBytes(profile.RandomBytes);
        try
        {
            return profile.Encoding switch
            {
                Encoding.Hex => Convert.ToHexStringLower(bytes),
                Encoding.Base64 => Convert.ToBase64String(bytes),
                Encoding.Base64UrlSafeStripped => Strip(Convert.ToBase64String(bytes)),
                _ => throw new ArgumentOutOfRangeException(nameof(profile), profile.Encoding, "Unsupported encoding.")
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>The letters and digits of <see cref="GenerateCharacters"/>: safe in any shell, URL or file.</summary>
    private const string Alphanumeric = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary> A value of exactly <paramref name="length"/> letters and digits, drawn uniformly
    /// by <see cref="RandomNumberGenerator"/>, for a secret whose consumer wants a set length
    /// rather than one of the key recipes. </summary>
    public static string GenerateCharacters(int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        return RandomNumberGenerator.GetString(Alphanumeric, length);
    }

    private const string Lowercase = "abcdefghijklmnopqrstuvwxyz";
    private const string Uppercase = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Digits = "0123456789";
    // No dollar sign: $(NAME) is the vault reference the pipelines substitute, so a generated value must never form one.
    private const string Symbols = "!@#%^&*()-_=+[]{}:;.,?";
    private const string HexAlphabet = "0123456789abcdef";

    /// <summary>The symbols a <see cref="VaultSecretCharacterSets.Symbols"/> secret draws from.</summary>
    public static string SymbolCharacters => Symbols;

    /// <summary>
    /// Generates the value the « Options… » dialog describes. Every character is an independent uniform draw
    /// from its alphabet by <see cref="RandomNumberGenerator"/> (rejection sampling, so no modulo bias; never
    /// <see cref="Random"/>). With <see cref="VaultSecretFormat.Characters"/> each enabled set is guaranteed at
    /// least one character (the usual password policy), the other positions are drawn from all the enabled sets
    /// together and the whole value is shuffled so the guaranteed characters are not at the start.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The length is outside the allowed range or the format is unknown.</exception>
    /// <exception cref="ArgumentException">The format is <see cref="VaultSecretFormat.Characters"/> and no set is enabled.</exception>
    public static string Generate(VaultSecretGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        switch (options.Validate())
        {
            case VaultSecretGenerationError.LengthOutOfRange:
                throw new ArgumentOutOfRangeException(nameof(options), options.Length,
                    $"The length must be between {VaultSecretGenerationOptions.MinLength} and {VaultSecretGenerationOptions.MaxLength}.");
            case VaultSecretGenerationError.UnknownFormat:
                throw new ArgumentOutOfRangeException(nameof(options), options.Format, "Unsupported format.");
            case VaultSecretGenerationError.NoCharacterSet:
                throw new ArgumentException("At least one character set must be enabled.", nameof(options));
        }

        var length = options.Length;
        return options.Format switch
        {
            VaultSecretFormat.Hexadecimal => RandomNumberGenerator.GetString(HexAlphabet, length),
            VaultSecretFormat.Base64 => EncodeRandomBytes(length, urlSafe: false),
            VaultSecretFormat.Base64Url => EncodeRandomBytes(length, urlSafe: true),
            _ => GenerateFromSets(options.Sets, length)
        };
    }

    /// <summary>R-100: exactly <paramref name="byteCount"/> random bytes, then the encoding, so the value decodes back to
    /// that many bytes (32 bytes give an AES-256 key). The standard form keeps its padding, the URL form carries none;
    /// the value has <see cref="VaultSecretGenerationOptions.EffectiveLength"/> characters.</summary>
    private static string EncodeRandomBytes(int byteCount, bool urlSafe)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        try
        {
            return urlSafe ? Base64Url.EncodeToString(bytes) : Convert.ToBase64String(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string GenerateFromSets(VaultSecretCharacterSets sets, int length)
    {
        var enabled = new List<string>(4);
        if (sets.HasFlag(VaultSecretCharacterSets.Lowercase)) enabled.Add(Lowercase);
        if (sets.HasFlag(VaultSecretCharacterSets.Uppercase)) enabled.Add(Uppercase);
        if (sets.HasFlag(VaultSecretCharacterSets.Digits)) enabled.Add(Digits);
        if (sets.HasFlag(VaultSecretCharacterSets.Symbols)) enabled.Add(Symbols);
        var union = string.Concat(enabled);

        var characters = new char[length];
        try
        {
            for (var i = 0; i < enabled.Count; i++)
                characters[i] = enabled[i][RandomNumberGenerator.GetInt32(enabled[i].Length)];
            for (var i = enabled.Count; i < length; i++)
                characters[i] = union[RandomNumberGenerator.GetInt32(union.Length)];

            // Fisher-Yates with the same unbiased source.
            for (var i = length - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (characters[i], characters[j]) = (characters[j], characters[i]);
            }
            return new string(characters);
        }
        finally
        {
            Array.Clear(characters);
        }
    }

    /// <summary>Mirrors <c>tr -d "/+="</c>: drops the three characters, keeps everything else.</summary>
    private static string Strip(string base64)
    {
        Span<char> buffer = base64.Length <= 128 ? stackalloc char[base64.Length] : new char[base64.Length];
        var written = 0;
        foreach (var character in base64)
            if (character is not ('/' or '+' or '=')) buffer[written++] = character;
        return new string(buffer[..written]);
    }
}
