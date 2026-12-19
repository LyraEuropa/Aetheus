// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;

namespace Aetheus.Agent.Core.Operations;

/// <summary>
/// The check at the heart of the agent's self-update (ADR-063, amended by R-20 on 2026-11-19). The bytes are hashed
/// here from the file on disk, not taken from the manifest or from a header, so what is checked is what will be
/// unpacked. Two cases are deliberately kept apart:
/// <list type="bullet">
/// <item><description><b>No signature at all</b> (the manifest entry carries no <c>signature</c> object): the archive IS
/// installed, only marked. Its size and SHA-256 measured on disk must still equal the manifest's, a mismatch is refused
/// and the file deleted; a Warning line says the archive is not signed, and the progress reported to the server says it
/// was installed unsigned (<see cref="UnsignedInstalledMessage"/>). This is a safety check removed on purpose, at the
/// user's request, so that an agent can still be deployed when the signing chain fails: an unsigned archive is only as
/// trustworthy as the server that serves it.</description></item>
/// <item><description><b>A signature that does not verify</b> (unknown or untrusted key, unsupported algorithm, malformed
/// value, other bytes, another version, commit or file name, a build that trusts no key): that is tampering, not
/// absence, and the archive stays REFUSED and deleted. There is no mode in which a badly signed archive is
/// installed.</description></item>
/// </list>
/// </summary>
internal sealed class AgentReleaseSignatureCheck(AgentReleaseTrust trust)
{
    /// <summary>The diagnostic reported to the server when a signed archive is refused.</summary>
    internal const string InvalidDiagnostic = "release signature invalid";

    /// <summary>The diagnostic agents built before R-20 report when the manifest carries no signature at all; this
    /// build installs such an archive, the backend still translates the diagnostic for the older agents.</summary>
    internal const string UnsignedDiagnostic = "release archive unsigned";

    /// <summary>The diagnostic reported when an unsigned archive on disk is not the size or SHA-256 the manifest
    /// declares.</summary>
    internal const string IntegrityDiagnostic = "release archive integrity mismatch";

    /// <summary>The message of the progress phases of an update that installs an unsigned archive.</summary>
    internal const string UnsignedInstalledMessage = "release archive unsigned: installed without signature";

    public async Task<AgentReleaseSignatureOutcome> VerifyAsync(
        ResolvedAgentReleaseArchive release,
        string archivePath,
        Func<string, TaskLogLevel, Task> onOutput,
        CancellationToken ct)
    {
        long size;
        string sha256;
        await using (var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
        {
            size = stream.Length;
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        }

        if (release.Archive.Signature is null)
            return await CheckUnsignedAsync(release, archivePath, size, sha256, onOutput).ConfigureAwait(false);

        var refusal = trust.Verify(release.SoftwareVersion, release.Commit, release.Archive, size, sha256);
        if (refusal is null)
        {
            await onOutput(
                $"Release signature verified (key {release.Archive.Signature.KeyId}).", TaskLogLevel.Info).ConfigureAwait(false);
            return AgentReleaseSignatureOutcome.Verified;
        }

        File.Delete(archivePath);
        await onOutput(
            $"Update refused: the agent archive {release.Archive.FileName} has no valid signature ({refusal}). It is not installed.",
            TaskLogLevel.Error).ConfigureAwait(false);
        return AgentReleaseSignatureOutcome.SignatureInvalid;
    }

    private static async Task<AgentReleaseSignatureOutcome> CheckUnsignedAsync(
        ResolvedAgentReleaseArchive release, string archivePath, long size, string sha256, Func<string, TaskLogLevel, Task> onOutput)
    {
        if (size != release.Archive.SizeBytes
            || !string.Equals(sha256, release.Archive.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(archivePath);
            await onOutput(
                $"Update refused: the unsigned agent archive {release.Archive.FileName} on disk is {size} bytes with SHA-256 "
                + $"{sha256}, the manifest declares {release.Archive.SizeBytes} bytes with SHA-256 {release.Archive.Sha256}. It is not installed.",
                TaskLogLevel.Error).ConfigureAwait(false);
            return AgentReleaseSignatureOutcome.IntegrityMismatch;
        }

        await onOutput(
            $"The agent archive {release.Archive.FileName} is NOT SIGNED: it is installed unsigned, only its size and SHA-256 "
            + "were checked against the manifest (ADR-063, R-20).",
            TaskLogLevel.Warning).ConfigureAwait(false);
        return AgentReleaseSignatureOutcome.Unsigned;
    }
}

/// <summary>What <see cref="AgentReleaseSignatureCheck"/> concluded about the archive on disk.</summary>
internal enum AgentReleaseSignatureOutcome
{
    /// <summary>Signed by a trusted key over this release and these bytes: installed.</summary>
    Verified,

    /// <summary>No signature at all, bytes matching the manifest: installed and marked unsigned.</summary>
    Unsigned,

    /// <summary>A signature that does not verify: refused, the file deleted.</summary>
    SignatureInvalid,

    /// <summary>No signature, and bytes that are not the manifest's: refused, the file deleted.</summary>
    IntegrityMismatch
}
