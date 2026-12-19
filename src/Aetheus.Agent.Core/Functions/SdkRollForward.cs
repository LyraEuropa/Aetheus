// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// The <c>rollForward</c> and <c>allowPrerelease</c> policy of a <c>global.json</c> <c>sdk</c> section, and the
/// question <c>ensure-dotnet-sdk</c> asks of it: does the SDK that <c>dotnet --version</c> reports from the manifest's
/// directory satisfy the pinned version, as <c>dotnet</c> itself accepts it? The executable has already chosen among
/// the installed SDKs (<c>latest*</c> prefers the highest, the others the closest), so what is checked is that its
/// choice lies inside the set the policy allows; only an SDK outside that set sends the step to the installer.
/// Allowed set, with <c>version</c> = major.minor.patch, the patch field split into a feature band (hundreds) and a
/// patch level within it: <c>disable</c> the exact version; <c>patch</c> and <c>latestPatch</c> (default when the key
/// is absent) the same major, minor and feature band with a patch level not below the pinned one; <c>feature</c> and
/// <c>latestFeature</c> the same major and minor, not below the pinned version; <c>minor</c> and <c>latestMinor</c> the
/// same major, not below; <c>major</c> and <c>latestMajor</c> anything not below. A prerelease SDK is refused when
/// <c>allowPrerelease</c> is false (default true, as outside Visual Studio) and is never "not below" its own release.
/// </summary>
internal sealed partial record SdkRollForward(string Policy, bool AllowPrerelease)
{
    /// <summary>Policy of a manifest that states none: the <c>dotnet</c> default.</summary>
    internal const string DefaultPolicy = "latestPatch";

    private static readonly string[] Policies =
        ["disable", "patch", "feature", "minor", "major", "latestPatch", "latestFeature", "latestMinor", "latestMajor"];

    [GeneratedRegex("^([0-9]+)\\.([0-9]+)\\.([0-9]+)(?:-([0-9A-Za-z.-]+))?(?:\\+[0-9A-Za-z.-]+)?$")]
    private static partial Regex VersionPattern();

    /// <summary>The strictest reading, used when the manifest cannot be read as JSON: the pinned version only.</summary>
    internal static SdkRollForward Exact { get; } = new("disable", true);

    /// <summary>
    /// Reads the policy from the manifest text (comments and trailing commas allowed, as <c>dotnet</c> does).
    /// An unparsable manifest yields <see cref="Exact"/>, the behavior before the policy was honored; an unknown
    /// <c>rollForward</c> value is an error, as it is for <c>dotnet</c>.
    /// </summary>
    internal static (SdkRollForward? Policy, string? Error) Read(string manifestText)
    {
        JsonElement sdk;
        try
        {
            using var document = JsonDocument.Parse(manifestText, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("sdk", out var section)
                || section.ValueKind != JsonValueKind.Object)
                return (new SdkRollForward(DefaultPolicy, true), null);
            sdk = section.Clone();
        }
        catch (JsonException)
        {
            return (Exact, null);
        }

        var policy = DefaultPolicy;
        if (sdk.TryGetProperty("rollForward", out var rollForward))
        {
            var value = rollForward.ValueKind == JsonValueKind.String ? rollForward.GetString() : null;
            policy = Policies.FirstOrDefault(known => string.Equals(known, value, StringComparison.OrdinalIgnoreCase))
                     ?? string.Empty;
            if (policy.Length == 0)
                return (null, $"Unsupported rollForward value '{rollForward}' in global.json");
        }

        var allowPrerelease = !sdk.TryGetProperty("allowPrerelease", out var allow) || allow.ValueKind != JsonValueKind.False;
        return (new SdkRollForward(policy, allowPrerelease), null);
    }

    /// <summary>Whether <paramref name="reported"/> (the output of <c>dotnet --version</c>) satisfies
    /// <paramref name="pinned"/> under this policy.</summary>
    internal bool Accepts(string pinned, string? reported)
    {
        if (string.IsNullOrEmpty(reported))
            return false;
        if (string.Equals(Policy, "disable", StringComparison.Ordinal))
            return string.Equals(reported, pinned, StringComparison.Ordinal);
        var want = VersionPattern().Match(pinned);
        var got = VersionPattern().Match(reported);
        if (!want.Success || !got.Success || (got.Groups[4].Success && !AllowPrerelease))
            return false;
        return NotBelow(want, got) && WithinReach(Core(want), Core(got));
    }

    /// <summary>The reported version is not below the pinned one; a prerelease is below the release it precedes.</summary>
    private static bool NotBelow(Match want, Match got) =>
        Core(got).CompareTo(Core(want)) switch
        {
            > 0 => true,
            0 => !got.Groups[4].Success,
            _ => false,
        };

    /// <summary>What the policy lets the version move across: the patch level, the feature band, the minor or the major.</summary>
    private bool WithinReach((int Major, int Minor, int Patch) want, (int Major, int Minor, int Patch) got) => Policy switch
    {
        "patch" or "latestPatch" => got.Major == want.Major && got.Minor == want.Minor && got.Patch / 100 == want.Patch / 100,
        "feature" or "latestFeature" => got.Major == want.Major && got.Minor == want.Minor,
        "minor" or "latestMinor" => got.Major == want.Major,
        _ => true,
    };

    private static (int Major, int Minor, int Patch) Core(Match match) =>
        (Number(match, 1), Number(match, 2), Number(match, 3));

    private static int Number(Match match, int group) =>
        int.TryParse(match.Groups[group].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : int.MaxValue;
}
