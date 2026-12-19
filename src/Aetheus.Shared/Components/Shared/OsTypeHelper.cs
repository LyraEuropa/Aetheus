// SPDX-License-Identifier: EUPL-1.2

namespace Aetheus.Shared.Components.Shared;

/// <summary>
/// Maps between the agent's free-text OS description, the structured <see cref="OsType"/>, and the
/// pipeline YAML <c>os:</c> token. Single source of truth so backend resolution and any UI agree.
/// </summary>
public static class OsTypeHelper
{
    /// <summary>Derive a structured <see cref="OsType"/> from the agent's free-text OS description.</summary>
    public static OsType FromDescription(string? osDescription)
    {
        if (string.IsNullOrWhiteSpace(osDescription)) return OsType.Unknown;
        if (osDescription.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return OsType.Windows;
        if (osDescription.Contains("Linux", StringComparison.OrdinalIgnoreCase)
            || osDescription.Contains("Ubuntu", StringComparison.OrdinalIgnoreCase)
            || osDescription.Contains("Debian", StringComparison.OrdinalIgnoreCase)
            || osDescription.Contains("CentOS", StringComparison.OrdinalIgnoreCase)
            || osDescription.Contains("Fedora", StringComparison.OrdinalIgnoreCase)
            || osDescription.Contains("Alpine", StringComparison.OrdinalIgnoreCase)
            || osDescription.Contains("Unix", StringComparison.OrdinalIgnoreCase))
            return OsType.Linux;
        return OsType.Unknown;
    }

    /// <summary>The <c>os:</c> token that says "no OS requirement" explicitly (PLAN-003): the stage runs on any
    /// online runner that meets its demands. Same effect as leaving <c>os</c> out.</summary>
    public const string Any = "any";

    /// <summary>True when <paramref name="os"/> is the explicit <see cref="Any"/> token.</summary>
    public static bool IsAny(string? os) => string.Equals(os?.Trim(), Any, StringComparison.OrdinalIgnoreCase);

    /// <summary>The <c>os:</c> token of an OS family: <c>linux</c>, <c>windows</c>, or null for <see cref="OsType.Unknown"/>.</summary>
    public static string? ToToken(OsType os) => os switch
    {
        OsType.Linux => "linux",
        OsType.Windows => "windows",
        _ => null
    };

    /// <summary>
    /// Parse a pipeline YAML <c>os:</c> token. Unset/empty ⇒ <see cref="OsType.Unknown"/> (no
    /// constraint). An unrecognized non-empty value also maps to Unknown; YAML validation surfaces
    /// it as a warning so a typo doesn't silently constrain to nothing.
    /// </summary>
    public static OsType Parse(string? os)
    {
        if (string.IsNullOrWhiteSpace(os)) return OsType.Unknown;
        return os.Trim().ToLowerInvariant() switch
        {
            "linux" or "ubuntu" or "unix" => OsType.Linux,
            "windows" or "win" => OsType.Windows,
            _ => OsType.Unknown
        };
    }

    /// <summary>True when <paramref name="os"/> is a non-empty token Parse does not recognize. A run
    /// parameter expression (<c>os: "${{ parameters.agentOs }}"</c>) is not: the launch substitutes it
    /// before any stage is placed, and refuses a value outside the parameter's allowed ones.</summary>
    public static bool IsUnrecognized(string? os)
        => !string.IsNullOrWhiteSpace(os) && !IsParameterExpression(os) && !IsAny(os) && Parse(os) == OsType.Unknown;

    /// <summary>True when <paramref name="os"/> is built from a run parameter (<c>${{ parameters.X }}</c>),
    /// so it only takes its value at launch (O-16: a template runs on the agent system its run chooses).</summary>
    public static bool IsParameterExpression(string? os)
        => os?.Contains("${{", StringComparison.Ordinal) == true;

    /// <summary>
    /// Effective runner OS: the structured <see cref="OsType"/> when known, else derived from the
    /// free-text description (servers enrolled before OS typing self-heal on their next heartbeat,
    /// but may still be <see cref="OsType.Unknown"/> in between).
    /// </summary>
    public static OsType Effective(OsType osType, string? osDescription)
        => osType == OsType.Unknown ? FromDescription(osDescription) : osType;

    /// <summary>Single source of truth for "does this server run Windows" decisions (F-005).</summary>
    public static bool IsWindows(OsType osType, string? osDescription)
        => Effective(osType, osDescription) == OsType.Windows;
}
