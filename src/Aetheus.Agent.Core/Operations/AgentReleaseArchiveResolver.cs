// SPDX-License-Identifier: EUPL-1.2
using System.Net.Http.Json;

namespace Aetheus.Agent.Core.Operations;

internal sealed class AgentReleaseArchiveResolver(
    IHttpClientFactory httpClientFactory,
    AetheusAgentOptions options)
{
    internal const long MaxArchiveBytes = 256L * 1024 * 1024;

    /// <summary>Diagnostic reported when the server publishes no manifest, or no archive for this platform (the
    /// downloads folder holds none): not a manifest that fails to read.</summary>
    internal const string ArchiveAbsentDiagnostic = "release archive absent";

    /// <summary>Diagnostic reported when the requested version is older than the running agent (ADR-063, no rollback).</summary>
    internal const string OlderDiagnostic = "release older than running agent";

    public async Task<AgentReleaseResolution> ResolveAsync(
        IReadOnlyDictionary<string, string>? envVars,
        bool isWindows,
        AgentReleaseTrust trust,
        string runningVersion,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        if (envVars is null
            || !envVars.TryGetValue("AETHEUS_AGENT_TARGET_VERSION", out var targetVersion)
            || string.IsNullOrWhiteSpace(targetVersion))
        {
            return AgentReleaseResolution.None;
        }

        // ADR-063: a signature is genuine for the old release it was made for, so it cannot tell a replayed old release
        // from a new one: the agent itself never installs a version lower than its own.
        if (await RefuseTargetAsync(targetVersion, runningVersion, onOutput).ConfigureAwait(false) is { } refusal)
            return AgentReleaseResolution.Failed(refusal);

        using var client = httpClientFactory.CreateClient("AetheusServerTransfer");
        var manifestUrl = $"{options.ServerUrl.TrimEnd('/')}/downloads/agent-release-manifest.json";
        using var response = await client.GetAsync(manifestUrl, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await onOutput(
                $"Release manifest download failed: HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                TaskLogLevel.Error).ConfigureAwait(false);
            return response.StatusCode == System.Net.HttpStatusCode.NotFound
                ? AgentReleaseResolution.Failed(ArchiveAbsentDiagnostic)
                : AgentReleaseResolution.Failed(InvalidDiagnostic);
        }

        var manifest = await response.Content
            .ReadFromJsonAsync<AgentReleaseManifestDto>(cancellationToken: ct)
            .ConfigureAwait(false);
        // A backend without agent-release-manifest.json (a Development host with no release archives built)
        // answers a manifest with no archive at all: it is absent, not malformed.
        if (manifest is { Archives.Count: 0 })
        {
            await onOutput(
                "The server publishes no agent release archive (no agent-release-manifest.json or no archive in its downloads folder).",
                TaskLogLevel.Error).ConfigureAwait(false);
            return AgentReleaseResolution.Failed(ArchiveAbsentDiagnostic);
        }

        if (!IsValidManifest(manifest, targetVersion))
        {
            await onOutput(
                $"Release manifest does not describe requested version {targetVersion} and the supported protocol window.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return AgentReleaseResolution.Failed(InvalidDiagnostic);
        }

        var platform = isWindows ? "windows" : "linux";
        var archive = manifest!.Archives.SingleOrDefault(item =>
            item.Platform == platform && item.Architecture == "x64");
        if (archive is null)
        {
            await onOutput(
                $"Release manifest has no {platform}-x64 archive.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return AgentReleaseResolution.Failed(ArchiveAbsentDiagnostic);
        }

        if (!IsValidArchive(archive))
        {
            await onOutput(
                $"Release manifest has no valid {platform}-x64 archive.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return AgentReleaseResolution.Failed(InvalidDiagnostic);
        }

        // ADR-063: a signature this build can never accept is refused here, before 100 MB are downloaded for nothing; the
        // signature itself is verified on the file. No signature at all is not a refusal since R-20: the archive is
        // installed and marked unsigned (AgentReleaseSignatureCheck).
        if (await RefuseSignatureAsync(archive, platform, trust, onOutput).ConfigureAwait(false) is { } refused)
            return AgentReleaseResolution.Failed(refused);
        if (archive.Signature is null)
        {
            await onOutput(
                $"Release manifest carries no signature for the {platform}-x64 archive: it will be installed UNSIGNED, "
                + "only its size and SHA-256 are checked (ADR-063, R-20).",
                TaskLogLevel.Warning).ConfigureAwait(false);
        }

        return AgentReleaseResolution.Resolved(new ResolvedAgentReleaseArchive(
            manifest.SoftwareVersion,
            manifest.Commit.ToLowerInvariant(),
            archive));
    }

    /// <summary>The diagnostic when the requested version cannot be installed by the running agent: older than itself
    /// (no rollback) or not a version at all. An equal version is allowed (a repair reinstall of the same signed release).</summary>
    private static async Task<string?> RefuseTargetAsync(
        string targetVersion, string runningVersion, Func<string, TaskLogLevel, Task> onOutput)
    {
        if (!TryParseCore(targetVersion, out var target) || !TryParseCore(runningVersion, out var running))
        {
            await onOutput(
                $"Requested version '{targetVersion}' or running version '{runningVersion}' is not a version: update refused.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return InvalidDiagnostic;
        }
        if (target >= running)
            return null;
        await onOutput(
            $"Update refused: version {targetVersion} is older than the running agent {runningVersion} (no rollback, "
            + "a validly signed old release must not be replayable).",
            TaskLogLevel.Error).ConfigureAwait(false);
        return OlderDiagnostic;
    }

    /// <summary>The numeric part of a SemVer string (before any pre-release or build suffix).</summary>
    private static bool TryParseCore(string value, out Version version)
    {
        var end = value.IndexOfAny(['-', '+']);
        return Version.TryParse(end < 0 ? value : value[..end], out version!);
    }

    /// <summary>The diagnostic when a signed archive could not be installed by this build whatever its bytes: an
    /// incomplete signature, a build that trusts no key, or a key it does not trust. An archive with no signature at all
    /// is not refused here (R-20): absence is only marked, a signature that cannot verify is tampering.</summary>
    private static async Task<string?> RefuseSignatureAsync(
        AgentReleaseArchiveDto archive, string platform, AgentReleaseTrust trust, Func<string, TaskLogLevel, Task> onOutput)
    {
        if (SignatureRefusal(archive, platform, trust) is not { } refusal)
            return null;
        await onOutput(refusal.Message, TaskLogLevel.Error).ConfigureAwait(false);
        return refusal.Diagnostic;
    }

    private static (string Diagnostic, string Message)? SignatureRefusal(
        AgentReleaseArchiveDto archive, string platform, AgentReleaseTrust trust) =>
        archive.Signature switch
        {
            null => null,
            _ when trust.Count == 0 => (AgentReleaseSignatureCheck.InvalidDiagnostic,
                "This build embeds no trusted agent release key, so it accepts no archive."),
            { KeyId: null or "" } or { Algorithm: null or "" } or { Value: null or "" } => (AgentReleaseSignatureCheck.InvalidDiagnostic,
                $"Release manifest carries an incomplete signature for the {platform}-x64 archive."),
            { } signature when !trust.Trusts(signature.KeyId) => (AgentReleaseSignatureCheck.InvalidDiagnostic,
                $"The signing key {signature.KeyId} of the {platform}-x64 archive is not trusted by this build."),
            _ => null
        };

    internal const string InvalidDiagnostic = "release manifest invalid";

    private static bool IsValidManifest(AgentReleaseManifestDto? manifest, string targetVersion) =>
        manifest is not null
        && string.Equals(manifest.SoftwareVersion, targetVersion, StringComparison.Ordinal)
        && manifest.ProtocolVersion == AgentProtocol.CurrentVersion
        && manifest.MinimumSupportedProtocol <= AgentProtocol.CurrentVersion
        && manifest.MaximumSupportedProtocol >= AgentProtocol.CurrentVersion
        && manifest.Commit.Length is 40 or 64
        && manifest.Commit.All(Uri.IsHexDigit);

    private static bool IsValidArchive(AgentReleaseArchiveDto? archive) =>
        archive is not null
        && Path.GetFileName(archive.FileName) == archive.FileName
        && archive.SizeBytes > 0
        && archive.SizeBytes <= MaxArchiveBytes
        && archive.Sha256.Length == 64
        && archive.Sha256.All(Uri.IsHexDigit);
}

/// <summary>Outcome of the release lookup: the archive, or the fixed diagnostic reported when a target version
/// was asked and could not be resolved, or neither when no target version was asked.</summary>
internal sealed record AgentReleaseResolution(ResolvedAgentReleaseArchive? Release, string? FailureDiagnostic)
{
    public static AgentReleaseResolution None { get; } = new(null, null);

    public static AgentReleaseResolution Resolved(ResolvedAgentReleaseArchive release) => new(release, null);

    public static AgentReleaseResolution Failed(string diagnostic) => new(null, diagnostic);
}

internal sealed record ResolvedAgentReleaseArchive(
    string SoftwareVersion,
    string Commit,
    AgentReleaseArchiveDto Archive);
