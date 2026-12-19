// SPDX-License-Identifier: EUPL-1.2
using Microsoft.AspNetCore.Components;

namespace Aetheus.WebAnalytics;

/// <summary>Footer link to the privacy notice; renders nothing while the notice is not served.</summary>
public class PrivacyNoticeLinkBase : ComponentBase
{
    [Inject] protected AetheusWebAnalyticsOptions Options { get; set; } = default!;
}
