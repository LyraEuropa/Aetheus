// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Front.Components.Servers;

/// <summary>Says in the user's language the sentences the backend and the agent store in English beside the outcome of a
/// scheduled reboot (<see cref="ServerRebootOutcomeDetails"/>). The name of a task, and what a command of the host printed,
/// are shown as they are.</summary>
internal static class ServerRebootDetailText
{
    private static readonly Dictionary<string, string> Sentences = new(StringComparer.Ordinal)
    {
        [ServerRebootOutcomeDetails.PackageCheck] = "ServerRebootDetailPackageCheck",
        [ServerRebootOutcomeDetails.OrderLost] = "ServerRebootDetailOrderLost",
        [ServerTaskNames.SystemUpdateBeforeReboot] = "ServerRebootDetailSystemUpdate",
        [ServerRebootOutcomeDetails.UpdateUnitRunning] = "ServerRebootDetailUpdateUnitRunning",
        [ServerRebootOutcomeDetails.DpkgLockHeld] = "ServerRebootDetailDpkgLockHeld",
        [ServerRebootOutcomeDetails.DpkgInterrupted] = "ServerRebootDetailDpkgInterrupted",
        [ServerRebootOutcomeDetails.RefusedInterrupted] = "ServerRebootDetailRefusedInterrupted"
    };

    private static readonly (string Start, string Key)[] Starts =
    [
        (ServerRebootOutcomeDetails.PackageStateUnknown, "ServerRebootDetailPackageStateUnknown"),
        (ServerRebootOutcomeDetails.DpkgAudit, "ServerRebootDetailDpkgAudit")
    ];

    public static string Say(IStringLocalizer<AppStrings> l, string? detail)
    {
        if (string.IsNullOrEmpty(detail)) return string.Empty;
        if (Sentences.TryGetValue(detail, out var key)) return l[key].Value;
        if (ServerRebootOutcomeDetails.TryReadProductionDeployment(detail, out var pipeline, out var run))
            return string.Format(CultureInfo.CurrentCulture, l["ServerRebootDetailDeployment"].Value, pipeline, run);
        if (detail.StartsWith(ServerRebootOutcomeDetails.OrderRefused, StringComparison.Ordinal))
        {
            var refusal = detail[ServerRebootOutcomeDetails.OrderRefused.Length..];
            var said = l["ServerRebootRefusal" + refusal];
            return string.Format(CultureInfo.CurrentCulture, l["ServerRebootDetailOrderRefused"].Value, said.ResourceNotFound ? refusal : said.Value);
        }

        foreach (var (start, sentence) in Starts)
        {
            if (detail.StartsWith(start, StringComparison.Ordinal))
                return string.Format(CultureInfo.CurrentCulture, l[sentence].Value, detail[start.Length..]);
        }

        return detail;
    }
}
