// SPDX-License-Identifier: EUPL-1.2
using System.Text.RegularExpressions;

namespace Aetheus.Shared.Components.Teamspeak;

/// <summary>
/// A1206-3: removes the secret values TeamSpeak writes in its answers and its server log: a privilege key
/// (<c>token=…</c>), a password (<c>virtualserver_password=…</c>, <c>password= "…"</c>) and an API key. The
/// agent applies it before a line leaves the server and the backend applies it again on receipt, since an
/// older agent sends the line as TeamSpeak wrote it.
/// </summary>
public static partial class TeamspeakSecretText
{
    /// <summary>What replaces a value; the same mark as every other masked log line.</summary>
    public const string Mark = "***";

    /// <summary>The names whose value is a secret, as they appear right before it. A line holding none of them
    /// needs no masking, which a database query can test too.</summary>
    public static readonly string[] Names = ["token=", "password=", "apikey="];

    /// <summary><paramref name="text"/> with every secret value replaced by <see cref="Mark"/>.</summary>
    public static string Mask(string text) =>
        string.IsNullOrEmpty(text) ? text : SecretRegex().Replace(text, $"${{name}}{Mark}");

    // A ServerQuery value has no space and no pipe (both are escaped); the server log quotes its passwords after a space.
    [GeneratedRegex("""(?<name>(?:token|password|apikey)=)(?:\s*"[^"]*"|[^\s|"]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretRegex();
}
