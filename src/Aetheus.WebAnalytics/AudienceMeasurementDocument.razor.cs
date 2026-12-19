// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components;

namespace Aetheus.WebAnalytics;

/// <summary>Parameters of <see cref="AudienceMeasurementDocument"/>, the audience-measurement page.</summary>
public abstract class AudienceMeasurementDocumentBase : ComponentBase
{
    [Parameter, EditorRequired] public AetheusWebAnalyticsOptions Options { get; set; } = default!;

    [Parameter] public bool OptedOut { get; set; }

    /// <summary>Where the refusal form posts: the address of the page request, query string included, as a
    /// form without an action would.</summary>
    [Parameter, EditorRequired] public string FormAction { get; set; } = string.Empty;

    /// <summary>The token of the refusal form, only on a host whose Razor page validates it (a host with an
    /// account preference writer); the anonymous endpoint has no antiforgery and passes none.</summary>
    [Parameter] public AntiforgeryTokenSet? Antiforgery { get; set; }
}
