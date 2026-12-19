// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

/// <summary>Global rule Cache-Control: a file of <c>/_framework/</c> may be kept without asking only when its
/// name carries a fingerprint of its bytes (<c>dotnet.alj2l7iu23.js</c>). Since .NET 11 the publish output also
/// ships the boot script under its bare name (<c>blazor.webassembly.js</c>); served immutable, a browser kept the
/// boot script of the previous SDK for a year in front of the new runtime (recette R-72).</summary>
internal static partial class FrameworkAssetNames
{
    /// <summary>The fingerprint the static web assets pipeline puts before the extension: ten lowercase letters
    /// or digits between two dots. The Apache vhost (<c>.pipeline/configs/apache/aetheus-app-https.conf</c>)
    /// matches the same pattern.</summary>
    internal const string FingerprintedPathPattern = @"^/_framework/(?:.+/)?[^/]+\.[a-z0-9]{10}\.[^/.]+$";

    [GeneratedRegex(FingerprintedPathPattern, RegexOptions.CultureInvariant)]
    private static partial Regex FingerprintedPath();

    /// <summary>True when the requested framework file's name carries a fingerprint, so its content can never
    /// change under that name.</summary>
    internal static bool IsFingerprinted(PathString path) =>
        path.HasValue && FingerprintedPath().IsMatch(path.Value);
}
