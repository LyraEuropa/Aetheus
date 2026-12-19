// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using Aetheus.Back.Tests.Architecture;

namespace Aetheus.Back.Tests;

/// <summary>R-37: the « Options… » generator (length, character sets, hexadecimal, base64, base64url): the length, the
/// sets, the guarantee that every enabled set appears, the refusals, and the absence of modulo bias.</summary>
public class VaultSecretGeneratorOptionsTests
{
    private const string Lowercase = "abcdefghijklmnopqrstuvwxyz";
    private const string Uppercase = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Digits = "0123456789";

    private static string Alphabet(VaultSecretCharacterSets sets) =>
        (sets.HasFlag(VaultSecretCharacterSets.Lowercase) ? Lowercase : string.Empty)
        + (sets.HasFlag(VaultSecretCharacterSets.Uppercase) ? Uppercase : string.Empty)
        + (sets.HasFlag(VaultSecretCharacterSets.Digits) ? Digits : string.Empty)
        + (sets.HasFlag(VaultSecretCharacterSets.Symbols) ? VaultSecretGenerator.SymbolCharacters : string.Empty);

    public static TheoryData<VaultSecretCharacterSets> EverySetCombination()
    {
        var data = new TheoryData<VaultSecretCharacterSets>();
        for (var mask = 1; mask <= (int)VaultSecretCharacterSets.All; mask++)
            data.Add((VaultSecretCharacterSets)mask);
        return data;
    }

    [Theory]
    [InlineData(VaultSecretFormat.Characters, VaultSecretGenerationOptions.MinLength)]
    [InlineData(VaultSecretFormat.Characters, VaultSecretGenerationOptions.DefaultLength)]
    [InlineData(VaultSecretFormat.Characters, VaultSecretGenerationOptions.MaxLength)]
    [InlineData(VaultSecretFormat.Hexadecimal, VaultSecretGenerationOptions.MinLength)]
    [InlineData(VaultSecretFormat.Hexadecimal, 63)]
    [InlineData(VaultSecretFormat.Hexadecimal, VaultSecretGenerationOptions.MaxLength)]
    public void Generate_ReturnsExactlyTheRequestedNumberOfCharacters(VaultSecretFormat format, int length)
    {
        var value = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(format, length));

        Assert.Equal(length, value.Length);
    }

    /// <summary>R-100: the base64 formats count random bytes, not characters, so a value decodes to exactly the bytes asked
    /// (32 bytes, an AES-256 key, give 44 standard characters with their padding, 43 URL ones). The other formats keep the
    /// number of characters they were given.</summary>
    [Theory]
    [InlineData(VaultSecretFormat.Base64, 8, 12)]
    [InlineData(VaultSecretFormat.Base64, 9, 12)]
    [InlineData(VaultSecretFormat.Base64, 32, 44)]
    [InlineData(VaultSecretFormat.Base64, 33, 44)]
    [InlineData(VaultSecretFormat.Base64, 256, 344)]
    [InlineData(VaultSecretFormat.Base64Url, 8, 11)]
    [InlineData(VaultSecretFormat.Base64Url, 9, 12)]
    [InlineData(VaultSecretFormat.Base64Url, 32, 43)]
    [InlineData(VaultSecretFormat.Base64Url, 33, 44)]
    [InlineData(VaultSecretFormat.Base64Url, 256, 342)]
    [InlineData(VaultSecretFormat.Hexadecimal, 33, 33)]
    [InlineData(VaultSecretFormat.Characters, 33, 33)]
    public void Generate_Base64Formats_CountBytes_OtherFormatsCountCharacters(VaultSecretFormat format, int requested, int expectedCharacters)
    {
        var options = new VaultSecretGenerationOptions(format, requested);

        Assert.Equal(expectedCharacters, options.EffectiveLength);
        Assert.Equal(expectedCharacters, VaultSecretGenerator.Generate(options).Length);
    }

    /// <summary>Every length of the range gives a value that decodes to exactly that many bytes: base64 with the standard
    /// decoder (padding kept, so a multiple of 4), base64url with the URL decoder (no padding).</summary>
    [Fact]
    public void Generate_Base64AndBase64Url_DecodeToExactlyTheRequestedBytes()
    {
        for (var length = VaultSecretGenerationOptions.MinLength; length <= VaultSecretGenerationOptions.MaxLength; length++)
        {
            var standard = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Base64, length));
            Assert.Equal(0, standard.Length % 4);
            var standardBytes = Convert.FromBase64String(standard);
            Assert.Equal(standard, Convert.ToBase64String(standardBytes));
            Assert.Equal(length, standardBytes.Length);

            var url = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Base64Url, length));
            Assert.DoesNotContain('=', url);
            var urlBytes = System.Buffers.Text.Base64Url.DecodeFromChars(url);
            Assert.Equal(url, System.Buffers.Text.Base64Url.EncodeToString(urlBytes));
            Assert.Equal(length, urlBytes.Length);
        }
    }

    /// <summary>The symbols never form a <c>$(NAME)</c> reference (or any substitution that starts with a dollar sign).</summary>
    [Fact]
    public void SymbolCharacters_HaveNoDollarSign()
    {
        Assert.DoesNotContain('$', VaultSecretGenerator.SymbolCharacters);
        for (var attempt = 0; attempt < 200; attempt++)
            Assert.DoesNotContain('$', VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Characters, VaultSecretGenerationOptions.MaxLength, VaultSecretCharacterSets.All)));
    }

    [Theory]
    [MemberData(nameof(EverySetCombination))]
    public void Generate_Characters_UsesOnlyTheEnabledSets(VaultSecretCharacterSets sets)
    {
        var allowed = Alphabet(sets);
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var value = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Characters, 40, sets));
            Assert.All(value, character => Assert.Contains(character, allowed));
        }
    }

    /// <summary>The policy every password form asks: each enabled set is present, even at the shortest length with every set on.</summary>
    [Theory]
    [MemberData(nameof(EverySetCombination))]
    public void Generate_Characters_AlwaysContainsEveryEnabledSet(VaultSecretCharacterSets sets)
    {
        var options = new VaultSecretGenerationOptions(VaultSecretFormat.Characters, VaultSecretGenerationOptions.MinLength, sets);
        for (var attempt = 0; attempt < 300; attempt++)
        {
            var value = VaultSecretGenerator.Generate(options);
            foreach (var set in new[] { VaultSecretCharacterSets.Lowercase, VaultSecretCharacterSets.Uppercase, VaultSecretCharacterSets.Digits, VaultSecretCharacterSets.Symbols })
            {
                if (sets.HasFlag(set))
                    Assert.True(value.Any(character => Alphabet(set).Contains(character)), $"{set} missing from a value generated with {sets}.");
            }
        }
    }

    /// <summary>Every character of every enabled set can come out: over many draws none is missing.</summary>
    [Fact]
    public void Generate_Characters_EveryCharacterOfTheEnabledSetsCanAppear()
    {
        var options = new VaultSecretGenerationOptions(VaultSecretFormat.Characters, VaultSecretGenerationOptions.MaxLength, VaultSecretCharacterSets.All);
        var seen = new HashSet<char>();
        for (var attempt = 0; attempt < 100; attempt++)
            seen.UnionWith(VaultSecretGenerator.Generate(options));

        Assert.Equal(Alphabet(VaultSecretCharacterSets.All).Order(), seen.Order());
    }

    [Fact]
    public void Generate_Hexadecimal_IsLowercaseHex()
    {
        var value = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Hexadecimal, 64));

        Assert.Matches("^[0-9a-f]{64}$", value);
    }

    [Fact]
    public void Generate_Base64_UsesTheStandardAlphabet()
    {
        var seen = new HashSet<char>();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var value = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Base64, VaultSecretGenerationOptions.MaxLength));
            Assert.Matches("^[A-Za-z0-9+/]+={0,2}$", value);
            seen.UnionWith(value);
        }

        Assert.Contains('+', seen);
        Assert.Contains('/', seen);
    }

    [Fact]
    public void Generate_Base64Url_UsesTheUrlSafeAlphabetWithoutPadding()
    {
        var seen = new HashSet<char>();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var value = VaultSecretGenerator.Generate(new VaultSecretGenerationOptions(VaultSecretFormat.Base64Url, VaultSecretGenerationOptions.MaxLength));
            Assert.Matches("^[A-Za-z0-9_-]+$", value);
            seen.UnionWith(value);
        }

        Assert.Contains('-', seen);
        Assert.Contains('_', seen);
    }

    [Fact]
    public void Generate_NeverRepeatsItself()
    {
        var values = new HashSet<string>(StringComparer.Ordinal);
        for (var attempt = 0; attempt < 200; attempt++)
            Assert.True(values.Add(VaultSecretGenerator.Generate(new VaultSecretGenerationOptions())), "Generated a duplicate value.");
    }

    [Theory]
    [InlineData(VaultSecretGenerationOptions.MinLength - 1)]
    [InlineData(VaultSecretGenerationOptions.MaxLength + 1)]
    [InlineData(0)]
    [InlineData(-5)]
    public void Generate_RefusesALengthOutsideTheBounds(int length)
    {
        var options = new VaultSecretGenerationOptions(VaultSecretFormat.Hexadecimal, length);

        Assert.Equal(VaultSecretGenerationError.LengthOutOfRange, options.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => VaultSecretGenerator.Generate(options));
    }

    [Fact]
    public void Generate_RefusesCharactersWithNoSetEnabled()
    {
        var options = new VaultSecretGenerationOptions(VaultSecretFormat.Characters, 32, VaultSecretCharacterSets.None);

        Assert.Equal(VaultSecretGenerationError.NoCharacterSet, options.Validate());
        Assert.Throws<ArgumentException>(() => VaultSecretGenerator.Generate(options));
    }

    [Fact]
    public void Generate_IgnoresTheSetsOfAnEncodedFormat()
    {
        var options = new VaultSecretGenerationOptions(VaultSecretFormat.Hexadecimal, 32, VaultSecretCharacterSets.None);

        Assert.Null(options.Validate());
        Assert.Matches("^[0-9a-f]{32}$", VaultSecretGenerator.Generate(options));
    }

    [Fact]
    public void Generate_RefusesAnUnknownFormat()
    {
        var options = new VaultSecretGenerationOptions((VaultSecretFormat)99, 32);

        Assert.Equal(VaultSecretGenerationError.UnknownFormat, options.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => VaultSecretGenerator.Generate(options));
    }

    // Chi-square statistic of the observed counts against the expected count of each character.
    private static double ChiSquare(IReadOnlyDictionary<char, int> counts, string alphabet, Func<char, double> expected) =>
        alphabet.Sum(character => Math.Pow(counts.GetValueOrDefault(character) - expected(character), 2) / expected(character));

    // Six standard deviations above the mean of a chi-square with the alphabet's degrees of freedom, plus a small
    // margin: a false alarm is below one in a million, while the modulo bias of a byte reduced by % is far above it.
    private static double Threshold(int alphabetLength) => (alphabetLength - 1) + 6 * Math.Sqrt(2.0 * (alphabetLength - 1)) + 20;

    private const int Draws = 2000;

    private static Dictionary<char, int> Count(IEnumerable<string> values)
    {
        var counts = new Dictionary<char, int>();
        foreach (var character in values.SelectMany(value => value))
            counts[character] = counts.GetValueOrDefault(character) + 1;
        return counts;
    }

    private static IEnumerable<string> Draw(VaultSecretGenerationOptions options, int draws) =>
        Enumerable.Range(0, draws).Select(_ => VaultSecretGenerator.Generate(options));

    /// <summary>The characters follow a uniform law: no modulo bias in the three encoded formats and in the sets.</summary>
    [Theory]
    [InlineData(VaultSecretFormat.Hexadecimal, VaultSecretCharacterSets.None, Digits + "abcdef")]
    [InlineData(VaultSecretFormat.Base64, VaultSecretCharacterSets.None, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/")]
    [InlineData(VaultSecretFormat.Base64Url, VaultSecretCharacterSets.None, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_")]
    [InlineData(VaultSecretFormat.Characters, VaultSecretCharacterSets.Digits, Digits)]
    [InlineData(VaultSecretFormat.Characters, VaultSecretCharacterSets.Lowercase, Lowercase)]
    public void Generate_CharactersAreUniformlyDistributed(VaultSecretFormat format, VaultSecretCharacterSets sets, string alphabet)
    {
        // The base64 formats count bytes (R-100): 255 bytes, a multiple of 3, fill whole groups, so no padding and no
        // partially filled last character skews the law.
        var length = format is VaultSecretFormat.Base64 or VaultSecretFormat.Base64Url ? 255 : VaultSecretGenerationOptions.MaxLength;
        var options = new VaultSecretGenerationOptions(format, length, sets);
        var counts = Count(Draw(options, Draws));
        var expected = (double)Draws * options.EffectiveLength / alphabet.Length;

        var statistic = ChiSquare(counts, alphabet, _ => expected);

        Assert.True(statistic < Threshold(alphabet.Length), $"chi-square {statistic:F1} over {alphabet.Length} characters: the draw is biased.");
    }

    /// <summary>All four sets together (the symbols included). Each set is guaranteed one character, so a character of a set of
    /// size k is expected <c>draws * ((length - sets) / union + 1 / k)</c> times: the statistic is measured against that law.</summary>
    [Fact]
    public void Generate_AllSetsTogether_FollowsTheGuaranteedUniformLaw()
    {
        var alphabet = Alphabet(VaultSecretCharacterSets.All);
        var options = new VaultSecretGenerationOptions(VaultSecretFormat.Characters, VaultSecretGenerationOptions.MaxLength, VaultSecretCharacterSets.All);
        double SetSize(char character) =>
            Lowercase.Contains(character) ? Lowercase.Length
            : Uppercase.Contains(character) ? Uppercase.Length
            : Digits.Contains(character) ? Digits.Length
            : VaultSecretGenerator.SymbolCharacters.Length;
        double Expected(char character) => Draws * ((VaultSecretGenerationOptions.MaxLength - 4.0) / alphabet.Length + 1.0 / SetSize(character));

        var statistic = ChiSquare(Count(Draw(options, Draws)), alphabet, Expected);

        Assert.True(statistic < Threshold(alphabet.Length), $"chi-square {statistic:F1} over {alphabet.Length} characters: the draw is biased.");
    }

    /// <summary>The control that gives the test its meaning: a byte reduced by <c>%</c> over a 100-character alphabet (the way a
    /// naive generator picks; 256 is not a multiple of 100) lands far above the threshold of the checks above.</summary>
    [Fact]
    public void ModuloBias_IsDetectedByTheSameStatistic()
    {
        var alphabet = new string(Enumerable.Range(33, 100).Select(code => (char)code).ToArray());
        var biased = Enumerable.Range(0, 400)
            .Select(_ => new string(RandomNumberGenerator.GetBytes(VaultSecretGenerationOptions.MaxLength).Select(b => alphabet[b % alphabet.Length]).ToArray()));
        var expected = 400.0 * VaultSecretGenerationOptions.MaxLength / alphabet.Length;

        var statistic = ChiSquare(Count(biased), alphabet, _ => expected);

        Assert.True(statistic > Threshold(alphabet.Length) * 3, $"chi-square {statistic:F1}: the control should be biased.");
    }

    /// <summary>The value comes from <c>RandomNumberGenerator</c>, never from <c>System.Random</c>.</summary>
    [Fact]
    public void Generator_NeverUsesSystemRandom()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryScan.Root, "src", "Aetheus.Shared", "Components", "Vaults", "VaultSecretGenerator.cs"));

        Assert.Contains("RandomNumberGenerator", source, StringComparison.Ordinal);
        Assert.DoesNotContain("new Random(", source, StringComparison.Ordinal);
        Assert.DoesNotContain("Random.Shared", source, StringComparison.Ordinal);
    }
}
