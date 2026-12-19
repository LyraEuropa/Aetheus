// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components;

namespace Aetheus.WebAnalytics;

/// <summary>Parameters of <see cref="PrivacyNoticeDocument"/>, the general privacy notice.</summary>
public abstract class PrivacyNoticeDocumentBase : ComponentBase
{
    [Parameter, EditorRequired] public AetheusWebAnalyticsOptions Options { get; set; } = default!;

    /// <summary>The measurement really runs on this host: switched on, and not held back by
    /// <see cref="AetheusWebAnalyticsOptions.ProductionOnly"/> outside production.</summary>
    [Parameter] public bool MeasurementActive { get; set; }

    /// <summary>The package's cookies, then the host's own, each name once.</summary>
    [Parameter, EditorRequired] public IReadOnlyList<PrivacyNoticeCookie> Cookies { get; set; } = [];
}
