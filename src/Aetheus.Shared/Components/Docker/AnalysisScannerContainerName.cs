// SPDX-License-Identifier: EUPL-1.2
using System.Buffers;
using System.Globalization;

namespace Aetheus.Shared.Components.Docker;

/// <summary>The name of the disposable container an analysis scanner runs in (<c>docker run --rm</c>, every capability
/// dropped, a read-only root, its memory bounded by the scanner manifest): <c>aetheus-scan-</c> and 32 lowercase hex
/// digits. The agent names it here, the control plane recognises it here.</summary>
public static class AnalysisScannerContainerName
{
    public const string Prefix = "aetheus-scan-";
    private const int IdLength = 32;

    /// <summary>A new unique name.</summary>
    public static string New() => Prefix + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    /// <summary>Whether <paramref name="name"/> is exactly a name <see cref="New"/> gives.</summary>
    public static bool Matches(string? name) =>
        name is not null
        && name.Length == Prefix.Length + IdLength
        && name.StartsWith(Prefix, StringComparison.Ordinal)
        && !name.AsSpan(Prefix.Length).ContainsAnyExcept(LowerHexDigits);

    private static readonly SearchValues<char> LowerHexDigits = SearchValues.Create("0123456789abcdef");
}
