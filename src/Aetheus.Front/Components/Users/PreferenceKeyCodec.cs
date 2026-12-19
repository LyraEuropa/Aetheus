// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text;

namespace Aetheus.Front.Components.Users;

/// <summary>
/// Maps the OE preference keys onto the key alphabet of <c>api/users/me/preferences</c>
/// (<see cref="UserPreferenceRules.IsValidKey"/>: letters, digits, dot, dash, underscore, colon) and back (O-12).
/// OE derives the key of a grid without a <c>StateKey</c> from the route, <c>omni.grid.route:/servers/*/apache#cols:...</c>,
/// whose slashes, stars and hash the API refuses (and a slash cannot travel in the key's path segment). Only the
/// part after <see cref="DerivedGridPrefix"/> is encoded, with <c>_</c> as escape: <c>__</c> for an underscore,
/// <c>_s</c> slash, <c>_a</c> star, <c>_h</c> hash, <c>_t</c> tilde, <c>_x</c> and two hex digits for any other byte
/// of its UTF-8 form. Every other key passes unchanged, so the keys already stored keep their name.
/// </summary>
internal static class PreferenceKeyCodec
{
    /// <summary>The start of every grid key OE derives from the route (<c>omni.grid.</c> then <c>route:</c>).</summary>
    internal const string DerivedGridPrefix = "omni.grid.route:";

    /// <summary>The key the API stores for the OE key <paramref name="key"/>.</summary>
    internal static string ToServer(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!key.StartsWith(DerivedGridPrefix, StringComparison.Ordinal))
            return key;

        var encoded = new StringBuilder(DerivedGridPrefix, key.Length * 2);
        foreach (var value in Encoding.UTF8.GetBytes(key[DerivedGridPrefix.Length..]))
        {
            var character = (char)value;
            switch (character)
            {
                case '_': encoded.Append("__"); break;
                case '/': encoded.Append("_s"); break;
                case '*': encoded.Append("_a"); break;
                case '#': encoded.Append("_h"); break;
                case '~': encoded.Append("_t"); break;
                default:
                    if (char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or ':')
                        encoded.Append(character);
                    else
                        encoded.Append("_x").Append(value.ToString("x2", CultureInfo.InvariantCulture));
                    break;
            }
        }
        return encoded.ToString();
    }

    /// <summary>
    /// The OE key of the stored key <paramref name="key"/>. A stored key under <see cref="DerivedGridPrefix"/> that
    /// this codec did not write (a broken escape) is answered as it is: OE then never asks for it.
    /// </summary>
    internal static string FromServer(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!key.StartsWith(DerivedGridPrefix, StringComparison.Ordinal))
            return key;

        var tail = key.AsSpan(DerivedGridPrefix.Length);
        var bytes = new List<byte>(tail.Length);
        for (var index = 0; index < tail.Length; index++)
        {
            if (tail[index] != '_')
            {
                bytes.Add((byte)tail[index]);
                continue;
            }

            if (++index >= tail.Length)
                return key;
            switch (tail[index])
            {
                case '_': bytes.Add((byte)'_'); break;
                case 's': bytes.Add((byte)'/'); break;
                case 'a': bytes.Add((byte)'*'); break;
                case 'h': bytes.Add((byte)'#'); break;
                case 't': bytes.Add((byte)'~'); break;
                case 'x' when index + 2 < tail.Length
                    && byte.TryParse(tail.Slice(index + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value):
                    bytes.Add(value);
                    index += 2;
                    break;
                default:
                    return key;
            }
        }
        return DerivedGridPrefix + Encoding.UTF8.GetString([.. bytes]);
    }
}
