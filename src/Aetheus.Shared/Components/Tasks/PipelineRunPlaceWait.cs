// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;

namespace Aetheus.Shared.Components.Tasks;

/// <summary>
/// The waiting reason a pipeline run shows while its queued step is held by the limit of pipeline runs of its server
/// (D21-27), healthy agent or not. Stored on the run in English like every other scheduler reason; the page recognises it
/// and says it in the reader's language. The limit's sentence does not name the runs that take the places: they change
/// while the wait goes on, and the "waiting since" clock restarts when the text changes.
/// </summary>
public static class PipelineRunPlaceWait
{
    private const string Prefix = "Waiting for a pipeline place on server '";
    private const string LimitMiddle = "': it executes at most ";
    private const string LimitSuffix = " pipeline run(s) at a time.";
    private const string DeploymentMiddle = "': it is kept for deployment ";
    private const string DeploymentNumber = " #";
    private const string DeploymentSuffix = " until that deployment ends.";

    public static string ForLimit(string serverName, int limit) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}{serverName}{LimitMiddle}{limit}{LimitSuffix}");

    public static string ForDeployment(string serverName, string pipelineName, int buildNumber) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Prefix}{serverName}{DeploymentMiddle}{pipelineName}{DeploymentNumber}{buildNumber}{DeploymentSuffix}");

    public static bool IsPlaceWait(string? reason) =>
        reason is not null && reason.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The reason was recorded by the claim of this server, whatever holds the place.</summary>
    public static bool IsFor(string? reason, string serverName) =>
        reason is not null && reason.StartsWith($"{Prefix}{serverName}': ", StringComparison.Ordinal);

    public static bool TryParseLimit(string? reason, out string serverName, out int limit)
    {
        limit = 0;
        return TrySplit(reason, LimitMiddle, LimitSuffix, out serverName, out var number)
            && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out limit);
    }

    public static bool TryParseDeployment(string? reason, out string serverName, out string pipelineName, out int buildNumber)
    {
        pipelineName = string.Empty;
        buildNumber = 0;
        if (!TrySplit(reason, DeploymentMiddle, DeploymentSuffix, out serverName, out var deployment))
            return false;
        var number = deployment.LastIndexOf(DeploymentNumber, StringComparison.Ordinal);
        if (number < 0
            || !int.TryParse(
                deployment.AsSpan(number + DeploymentNumber.Length), NumberStyles.None, CultureInfo.InvariantCulture, out buildNumber))
            return false;
        pipelineName = deployment[..number];
        return true;
    }

    private static bool TrySplit(string? reason, string middle, string suffix, out string serverName, out string rest)
    {
        serverName = string.Empty;
        rest = string.Empty;
        if (!IsPlaceWait(reason) || !reason!.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var at = reason.IndexOf(middle, Prefix.Length, StringComparison.Ordinal);
        if (at < 0)
            return false;
        serverName = reason[Prefix.Length..at];
        rest = reason[(at + middle.Length)..^suffix.Length];
        return true;
    }
}
