// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Aetheus.Shared.Components.Agents;

namespace Aetheus.Agent.Core.Functions;

/// <summary>
/// The <c>sign-agent-release</c> function (ADR-063): signs each archive of an agent release directory with the
/// ECDSA P-256 private key the pipeline's vault holds, and writes the signatures into
/// <c>agent-release-manifest.json</c>. The key is a PKCS#8 private key in base64 on one line (one line is what the run's
/// secret masking replaces), read from the run variable named by <c>key_variable</c> (default
/// <c>AGENT_SIGNING_PRIVATE_KEY</c>), used in memory only: it is written to no file, no log line and no output.
///
/// What it refuses, before it signs anything: no variable, a value that is not a P-256 private key, an empty
/// <c>trusted_keys</c> file, and a signing key whose public part that file does not list (an agent built from the
/// commit would then refuse every archive it signs and the fleet could never update). Each archive is hashed here,
/// from the file, and must equal what the manifest declares: the function signs what it measured. Every signature is
/// verified again, against the trusted keys, before the manifest is replaced. <c>check_only</c> stops after the key
/// checks, so a pipeline can learn at its start that the vault entry is missing.
/// Since the amendment of ADR-062 of 2026-12-16 it also signs <c>scannerManifestSha256</c> (the SHA-256 of the scanner
/// manifest the agent embeds), bound to the version and commit, into <c>scannerManifestSignature</c>: a backend relies on
/// that digest to refuse an update to a release built with another scanner manifest. A manifest that declares none (built
/// from a commit before the amendment) is signed as before and the log says its scanner manifest stays unknown.
/// </summary>
public sealed class SignAgentReleaseFunction : IPipelineFunction
{
    internal const string DefaultKeyVariable = "AGENT_SIGNING_PRIVATE_KEY";
    internal const string DefaultTrustedKeys = "src/Aetheus.Shared/Components/Agents/trusted-agent-release-keys.json";

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public string Name => PipelineFunctionCatalog.SignAgentRelease.Name;

    public async Task<PipelineFunctionResult> ExecuteAsync(PipelineFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.Workspace))
            return PipelineFunctionResult.Failure("The workspace is not set.");
        var workspace = Path.GetFullPath(context.Workspace);

        var trustedKeys = context.Parameters.GetValueOrDefault("trusted_keys") is { Length: > 0 } given ? given : DefaultTrustedKeys;
        var (trust, trustProblem) = await LoadTrustAsync(workspace, trustedKeys, cancellationToken).ConfigureAwait(false);
        if (trust is null)
            return PipelineFunctionResult.Failure(trustProblem!);

        var keyVariable = context.Parameters.GetValueOrDefault("key_variable") is { Length: > 0 } named ? named : DefaultKeyVariable;
        var (key, keyProblem) = LoadKey(FunctionShell.Variable(context, keyVariable), keyVariable, trust, trustedKeys);
        if (key is null)
            return PipelineFunctionResult.Failure(keyProblem!);
        using (key)
        {
            var keyId = AgentReleaseSignatureFormat.KeyId(key.ExportSubjectPublicKeyInfo());
            if (string.Equals(context.Parameters.GetValueOrDefault("check_only"), "true", StringComparison.OrdinalIgnoreCase))
            {
                await context.Log($"The agent signing key {keyId} is present and listed in {trustedKeys}.").ConfigureAwait(false);
                return PipelineFunctionResult.Success();
            }

            if (context.Parameters.GetValueOrDefault("directory") is not { Length: > 0 } relativeDirectory)
                return PipelineFunctionResult.Failure("The parameter 'directory' is required unless check_only is true.");
            var directory = Path.GetFullPath(relativeDirectory, workspace);
            if (!directory.StartsWith(Path.TrimEndingDirectorySeparator(workspace) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return PipelineFunctionResult.Failure($"The release directory must stay inside the workspace: {directory}");
            var (problem, scannerManifestSigned) = await SignAsync(directory, key, trust, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
                return PipelineFunctionResult.Failure(problem);
            await context.Log($"Agent release in {directory} signed with key {keyId}.").ConfigureAwait(false);
            await context.Log(scannerManifestSigned
                ? "Its scanner manifest digest is signed: a backend offers it only when it runs that scanner manifest."
                : "Its manifest declares no scanner manifest digest (built from a commit before ADR-062's amendment of 2026-12-16): a backend treats its scanner manifest as unknown.")
                .ConfigureAwait(false);
            return PipelineFunctionResult.Success();
        }
    }

    private static async Task<(AgentReleaseTrust? Trust, string? Problem)> LoadTrustAsync(
        string workspace, string relativePath, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(relativePath, workspace);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(workspace) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return (null, $"The trusted keys file must stay inside the workspace: {path}");
        if (!File.Exists(path))
            return (null, $"The trusted keys file {relativePath} does not exist.");
        try
        {
            var trust = AgentReleaseTrust.FromJson(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
            return trust.Count == 0
                ? (null, $"{relativePath} lists no trusted key: an agent built from this commit would refuse every update. Add the public key of the signing key first (docs/adr/ADR-063).")
                : (trust, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return (null, $"{relativePath} is not a valid trusted keys file: {ex.Message}");
        }
    }

    /// <summary>The private key, or why there is none. The messages never contain the value.</summary>
    private static (ECDsa? Key, string? Problem) LoadKey(
        string? value, string variable, AgentReleaseTrust trust, string trustedKeys)
    {
        if (value is null)
            return (null, $"The variable {variable} is not set: add the agent signing private key to the vault bound to this pipeline (docs/adr/ADR-063).");
        var key = ECDsa.Create();
        byte[]? der = null;
        try
        {
            der = Convert.FromBase64String(value.Trim());
            key.ImportPkcs8PrivateKey(der, out _);
            var spki = key.ExportSubjectPublicKeyInfo();
            if (!AgentReleaseSignatureFormat.TryImportPublicKey(spki, out var onCurve))
                return Refuse(key, $"The variable {variable} is not an ECDSA P-256 private key.");
            onCurve!.Dispose();
            return trust.Trusts(AgentReleaseSignatureFormat.KeyId(spki))
                ? (key, null)
                : Refuse(key, $"The public key of {variable} ({AgentReleaseSignatureFormat.KeyId(spki)}) is not listed in {trustedKeys}: "
                    + "an agent built from this commit would refuse every archive it signs.");
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return Refuse(key, $"The variable {variable} is not a base64 PKCS#8 ECDSA P-256 private key.");
        }
        finally
        {
            if (der is not null)
                CryptographicOperations.ZeroMemory(der);
        }
    }

    private static (ECDsa?, string?) Refuse(ECDsa key, string problem)
    {
        key.Dispose();
        return (null, problem);
    }

    private static async Task<(string? Problem, bool ScannerManifestSigned)> SignAsync(
        string directory, ECDsa key, AgentReleaseTrust trust, CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(directory, AgentReleaseManifest.FileName);
        if (!File.Exists(manifestPath))
            return ($"{AgentReleaseManifest.FileName} was not found in {directory}.", false);
        if (JsonNode.Parse(await File.ReadAllBytesAsync(manifestPath, cancellationToken).ConfigureAwait(false)) is not JsonObject manifest
            || manifest["archives"] is not JsonArray archives
            || archives.Count == 0
            || manifest["softwareVersion"]?.GetValue<string>() is not { Length: > 0 } version
            || manifest["commit"]?.GetValue<string>() is not { Length: > 0 } commit)
        {
            return ("The agent release manifest has no softwareVersion, commit or archives.", false);
        }

        foreach (var entry in archives.OfType<JsonObject>())
        {
            var problem = await SignArchiveAsync(directory, entry, key, trust, version, commit, cancellationToken).ConfigureAwait(false);
            if (problem is not null)
                return (problem, false);
        }
        if (SignScannerManifest(manifest, key, trust, version, commit) is { } scannerProblem)
            return (scannerProblem, false);

        var temporary = manifestPath + ".signing";
        try
        {
            await File.WriteAllTextAsync(temporary, manifest.ToJsonString(WriteOptions) + "\n", cancellationToken).ConfigureAwait(false);
            File.Move(temporary, manifestPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return (null, manifest["scannerManifestSignature"] is not null);
    }

    /// <summary>Signs the declared scanner manifest digest, verified again before it is written; null when done or when
    /// the manifest declares none.</summary>
    private static string? SignScannerManifest(JsonObject manifest, ECDsa key, AgentReleaseTrust trust, string version, string commit)
    {
        manifest.Remove("scannerManifestSignature");
        if (manifest["scannerManifestSha256"] is not { } declared)
            return null;
        if (declared.GetValueKind() != JsonValueKind.String
            || declared.GetValue<string>() is not { Length: 64 } sha
            || !sha.All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f'))
        {
            return "The agent release manifest declares a scannerManifestSha256 that is not a lowercase SHA-256; nothing is signed.";
        }
        var signature = AgentReleaseSignatureFormat.SignScannerManifest(key, version, commit, sha);
        if (trust.VerifyScannerManifest(version, commit, sha, signature) is { } refusal)
            return $"The signature just made for the scanner manifest digest does not verify ({refusal}).";
        manifest["scannerManifestSignature"] = JsonSerializer.SerializeToNode(signature, SignAgentReleaseJsonContext.Default.AgentReleaseSignatureDto);
        return null;
    }

    private static async Task<string?> SignArchiveAsync(
        string directory, JsonObject entry, ECDsa key, AgentReleaseTrust trust, string version, string commit,
        CancellationToken cancellationToken)
    {
        var dto = entry.Deserialize(SignAgentReleaseJsonContext.Default.AgentReleaseArchiveDto);
        if (dto is null || string.IsNullOrEmpty(dto.FileName) || Path.GetFileName(dto.FileName) != dto.FileName)
            return "The agent release manifest holds an invalid archive entry.";
        var path = Path.Combine(directory, dto.FileName);
        if (!File.Exists(path))
            return $"Agent archive {dto.FileName} is missing.";

        await using var stream = File.OpenRead(path);
        var size = stream.Length;
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (size != dto.SizeBytes || !string.Equals(sha256, dto.Sha256, StringComparison.OrdinalIgnoreCase))
            return $"Agent archive {dto.FileName} does not match the size and SHA-256 its manifest declares; nothing is signed.";

        var signature = AgentReleaseSignatureFormat.Sign(key, version, commit, dto, size, sha256);
        var refusal = trust.Verify(version, commit, dto with { Signature = signature }, size, sha256);
        if (refusal is not null)
            return $"The signature just made for {dto.FileName} does not verify ({refusal}).";
        entry["signature"] = JsonSerializer.SerializeToNode(signature, SignAgentReleaseJsonContext.Default.AgentReleaseSignatureDto);
        return null;
    }
}

// Source-generated (Web defaults, as the manifest is written): aetheus-fn is published trimmed, and the reflection-based
// overloads are trim errors there (IL2026, aetheus-agent run 5 failed on it).
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(AgentReleaseArchiveDto))]
[JsonSerializable(typeof(AgentReleaseSignatureDto))]
internal sealed partial class SignAgentReleaseJsonContext : JsonSerializerContext;
