// SPDX-License-Identifier: EUPL-1.2
using LyraEuropa.Blazor.Components;

namespace Aetheus.Front.Components.Pipelines;

public partial class StepStatusBadge
{
    [Inject] private IStringLocalizer<AppStrings> L { get; set; } = default!;

    [Parameter, EditorRequired] public PipelineStepRunDto Step { get; set; } = default!;
    [Parameter] public string? Class { get; set; }

    private LyraTone BadgeVariant => PipelineRunFormatting.GetStepBadge(Step) switch
    {
        LyraTone.Success => LyraTone.Success,
        LyraTone.Warning => LyraTone.Warning,
        LyraTone.Danger => LyraTone.Danger,
        LyraTone.Accent => LyraTone.Accent,
        _ => LyraTone.Neutral
    };

    /// <summary>Recette R-24: every failure is a filled red badge, a non-blocking one included (its tooltip
    /// says it did not block); only the advisory badge beside it stays an outline.</summary>
    private static LyraFill BadgeFill => LyraFill.Solid;

    /// <summary>The badge's icon fragment: every status has one (LE's Icon is a fragment).</summary>
    private RenderFragment StatusIcon => BadgeIcon.Of(PipelineRunFormatting.StepBadgeIcon(Step));
}
