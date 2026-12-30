// SPDX-License-Identifier: EUPL-1.2
using System.Collections.Concurrent;
using LyraEuropa.Blazor.Components;
using Microsoft.AspNetCore.Components;

namespace Aetheus.Front.Components.Shared;

/// <summary>
/// The icon of a text badge (recette R-44 and R-59, user rule of 2026-10-25): a badge whose text has no
/// number carries an icon, a badge that carries a number has none (it is a <see cref="NumberBadge"/>),
/// a one-letter grade is a filled badge without icon (see <see cref="GradeBadge"/>, R-107). The icons reuse the ones the
/// pipeline run statuses already use: Check for success, Close for a failure, Warning for attention.
/// </summary>
internal static class BadgeIcon
{
    private static readonly ConcurrentDictionary<LyraIconName, RenderFragment> Fragments = new();

    /// <summary>The icon of a badge that names a thing (a kind, a type, a tag, a verdict): the tone's icon,
    /// a generic tag for the neutral and accent tones.</summary>
    public static RenderFragment For(LyraTone tone) => Of(NameFor(tone));

    /// <summary>The icon of a badge that reports a state (active, stopped, installed...): same as
    /// <see cref="For"/>, except that the neutral tone is the "off" state (Prohibit) and the accent tone
    /// the "on" state (Check).</summary>
    public static RenderFragment ForState(LyraTone tone) => Of(StateNameFor(tone));

    /// <summary>R-4: the icon of a badge that reports the severity of a security finding: the same as
    /// <see cref="ForState"/>, except that the danger tone (critical) is a shield crossed out, because a bare cross
    /// reads as "close".</summary>
    public static RenderFragment ForSeverity(LyraTone tone) => Of(SeverityNameFor(tone));

    /// <summary>The icon fragment of one LE icon, ready for <c>LyraBadge.Icon</c>.</summary>
    public static RenderFragment Of(LyraIconName name) => Fragments.GetOrAdd(name, static icon => builder =>
    {
        builder.OpenComponent<LyraIcon>(0);
        builder.AddComponentParameter(1, nameof(LyraIcon.Name), icon);
        builder.CloseComponent();
    });

    internal static LyraIconName NameFor(LyraTone tone) => tone switch
    {
        LyraTone.Success => LyraIconName.Check,
        LyraTone.Danger => LyraIconName.Close,
        LyraTone.Warning => LyraIconName.Warning,
        LyraTone.Info => LyraIconName.Info,
        _ => LyraIconName.Tag
    };

    internal static LyraIconName SeverityNameFor(LyraTone tone) =>
        tone == LyraTone.Danger ? LyraIconName.ShieldX : StateNameFor(tone);

    internal static LyraIconName StateNameFor(LyraTone tone) => tone switch
    {
        LyraTone.Accent => LyraIconName.Check,
        LyraTone.Neutral => LyraIconName.Prohibit,
        _ => NameFor(tone)
    };
}
