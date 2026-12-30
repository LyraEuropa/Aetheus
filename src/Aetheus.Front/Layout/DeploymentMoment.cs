// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Aetheus.Front.Layout;

/// <summary> Kit rule DEPLOY-DEPLOYEDAT: the moment this front was deployed, shown as the tooltip of its version in the
/// application menu (<c>LyraAppMenu.DeployedAt</c>, « Déployé le 27/11/2026 à 19:20 »). The only source is
/// <c>App:DeployedAt</c>, which the static server writes from <c>DEPLOYED_AT</c>, the ISO 8601 UTC moment the deployment
/// pipeline hands the front container. Absent or not a moment (a local run, an older deployment): no tooltip, never an
/// error, and never a date computed here. </summary>
internal static class DeploymentMoment
{
    internal const string SettingKey = "App:DeployedAt";

    internal static DateTimeOffset? Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return DateTimeOffset.TryParse(configuration[SettingKey], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
    }
}
