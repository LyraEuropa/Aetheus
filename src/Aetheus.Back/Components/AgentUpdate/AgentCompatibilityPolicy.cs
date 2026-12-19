// SPDX-License-Identifier: EUPL-1.2
using NuGet.Versioning;

namespace Aetheus.Back.Components.AgentUpdate;

internal sealed class AgentCompatibilityPolicy(IAgentReleaseCatalog releases) : IAgentCompatibilityPolicy
{
    public AgentCompatibilityDto Evaluate(ServerDto server)
    {
        var release = releases.Current;
        var present = server.AgentCapabilities
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var required = RequiredCapabilities(server);
        var missing = required.Except(present, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        var available = releases.IsAvailable;
        var (status, reason) = ResolveStatus(server, release, available, missing);
        // R-20: an unsigned release is offered and installed, only marked.
        var targetUnsigned = available && AgentReleaseSignatureState.IsUnsigned(release);
        return new AgentCompatibilityDto
        {
            Status = status,
            Reason = reason,
            InstalledVersion = server.AgentVersion,
            // Before a release is published the catalog holds a placeholder, not a version to reach.
            TargetVersion = available ? release.SoftwareVersion : string.Empty,
            AgentProtocolVersion = server.AgentProtocolVersion,
            MinimumSupportedProtocol = release.MinimumSupportedProtocol,
            MaximumSupportedProtocol = release.MaximumSupportedProtocol,
            PresentCapabilities = present,
            MissingCapabilities = missing,
            TargetReleaseUnsigned = targetUnsigned,
            // Recorded by a confirmed unsigned update, or deduced: an agent at the version of the unsigned release
            // offered (installed by the installer from that release, for instance) came from it.
            InstalledReleaseUnsigned = server.AgentReleaseUnsigned
                || (targetUnsigned && string.Equals(server.AgentVersion, release.SoftwareVersion, StringComparison.Ordinal)),
            TargetScannerManifestSha256 = available ? AgentReleaseScannerManifest.DeclaredSha256(release) : null,
            BackendScannerManifestSha256 = AgentReleaseScannerManifest.BackendSha256
        };
    }

    public bool CanExecute(ServerDto server, string requiredCapability)
    {
        var compatibility = Evaluate(server);
        return server.Status == ServerStatus.Online
            && compatibility.AgentProtocolVersion is { } protocol
            && AgentProtocol.IsSupported(protocol)
            && compatibility.PresentCapabilities.Contains(requiredCapability, StringComparer.Ordinal);
    }

    private static (AgentCompatibilityStatus Status, AgentCompatibilityReason Reason) ResolveStatus(
        ServerDto server,
        AgentReleaseManifestDto release,
        bool available,
        IReadOnlyCollection<string> missing)
    {
        if (server.LastHeartbeat == default)
            return (AgentCompatibilityStatus.Unknown, AgentCompatibilityReason.NoHeartbeat);
        if (!NuGetVersion.TryParse(server.AgentVersion, out var installed))
            return (AgentCompatibilityStatus.UpdateRequired, AgentCompatibilityReason.InvalidSoftwareVersion);

        if (server.AgentProtocolVersion is not { } protocol
            || protocol < release.MinimumSupportedProtocol
            || protocol > release.MaximumSupportedProtocol)
            return (AgentCompatibilityStatus.UpdateRequired, AgentCompatibilityReason.UnsupportedProtocol);
        if (missing.Count > 0)
            return (AgentCompatibilityStatus.UpdateRequired, AgentCompatibilityReason.RequiredCapabilityMissing);
        // No release adopted yet (ADR-062): nothing to compare the installed version with, so the agent
        // is neither "up to date" nor updatable; the update actions refuse with the same reason.
        if (!available)
            return (AgentCompatibilityStatus.UpdatesUnavailable, AgentCompatibilityReason.NoAgentReleasePublished);
        if (!NuGetVersion.TryParse(release.SoftwareVersion, out var target))
            throw new InvalidOperationException($"Release version is invalid: {release.SoftwareVersion}");
        if (installed > target)
            return (AgentCompatibilityStatus.UpToDate, AgentCompatibilityReason.Current);

        return ResolveStatusAgainstRelease(server, release, installed, target);
    }

    // The scanner manifest is checked before the version comparison, so a Differs release is never UpToDate
    // or UpdateRecommended: the decision order below (Differs, then Unknown on a runner, then the versions) is binding.
    private static (AgentCompatibilityStatus Status, AgentCompatibilityReason Reason) ResolveStatusAgainstRelease(
        ServerDto server,
        AgentReleaseManifestDto release,
        NuGetVersion installed,
        NuGetVersion target)
    {
        var scanner = ResolveScannerManifestMatch(server, release, installed, target);
        if (scanner == AgentReleaseScannerManifestMatch.Differs)
            return (AgentCompatibilityStatus.ScannerManifestIncompatible, AgentCompatibilityReason.ScannerManifestDiffers);
        // Only a pipeline runner executes scanner steps: an unknown manifest is no reason to hold back any other agent.
        if (scanner == AgentReleaseScannerManifestMatch.Unknown && server.PipelineRunnerEnabled is true)
            return (AgentCompatibilityStatus.ScannerManifestIncompatible, AgentCompatibilityReason.ScannerManifestUnknown);

        return installed < target
            ? (AgentCompatibilityStatus.UpdateRecommended, AgentCompatibilityReason.OlderSoftware)
            : (AgentCompatibilityStatus.UpToDate, AgentCompatibilityReason.Current);
    }

    // ADR-062, amendment of 2026-12-16: an update installs the release, so its scanner manifest decides; an agent
    // already at the release's version runs that release, and when the release attests none its own report decides.
    private static AgentReleaseScannerManifestMatch ResolveScannerManifestMatch(
        ServerDto server,
        AgentReleaseManifestDto release,
        NuGetVersion installed,
        NuGetVersion target)
    {
        var scanner = AgentReleaseScannerManifest.Compare(release);
        if (installed == target && scanner == AgentReleaseScannerManifestMatch.Unknown)
            scanner = AgentReleaseScannerManifest.Compare(AgentReleaseScannerManifest.ReportedSha256(server));
        return scanner;
    }

    private static HashSet<string> RequiredCapabilities(ServerDto server)
    {
        var required = new HashSet<string>(StringComparer.Ordinal)
        {
            AgentCapabilities.SelfUpdate
        };
        if (server.PipelineRunnerEnabled is true)
            required.Add(AgentCapabilities.PipelineBuild);
        if (server.DeploymentTargetAvailable is true)
            required.Add(AgentCapabilities.Deployment);
        return required;
    }
}
