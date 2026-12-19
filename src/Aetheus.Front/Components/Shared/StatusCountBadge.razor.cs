// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using OmniEurope.Blazor.Components;

namespace Aetheus.Front.Components.Shared;

public partial class StatusCountBadge
{
    /// <summary>How many items are in the status. Zero renders nothing.</summary>
    [Parameter] public int Count { get; set; }

    /// <summary>The localized status name: the visible text and the tooltip.</summary>
    [Parameter, EditorRequired] public string Label { get; set; } = string.Empty;

    [Parameter] public OmniTone Tone { get; set; } = OmniTone.Neutral;

    [Parameter] public string? Class { get; set; }

    /// <summary>R14-6: the icon that stands for the status name when the badge's dashboard tile is narrow. Null
    /// (the default) keeps the name visible at every width, as the badge rule of 2026-10-25 says.</summary>
    [Parameter] public OmniIconName? Icon { get; set; }

    private string CountText => Count.ToString(CultureInfo.CurrentCulture);

    private string AccessibleName => $"{CountText} {Label}";

    private string CssClass => string.IsNullOrWhiteSpace(Class) ? "status-count-badge" : $"status-count-badge {Class}";

    /// <summary>The wide badge is hidden, not removed, when the narrow one takes over: it only carries the
    /// modifier when there is a narrow one to take over.</summary>
    private string WideCssClass => Icon is null ? CssClass : $"{CssClass} status-count-badge--wide";
}
