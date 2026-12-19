// SPDX-License-Identifier: EUPL-1.2
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Aetheus.Shared.Components.Shared;
using Aetheus.Tests.Shared;

namespace Aetheus.Agent.Core.Tests;

/// <summary>What the stand-in backend serves for one self-update, and how it departs from an honest, signed release.
/// Every property defaults to the honest value.</summary>
internal sealed record ReleaseServing
{
    public string Platform { get; init; } = "linux";

    /// <summary>The SHA-256 the manifest declares; the real one of the served bytes by default.</summary>
    public string? DeclaredSha { get; init; }

    /// <summary>The <c>X-Content-SHA256</c> header; the declared SHA-256 by default.</summary>
    public string? ServedSha { get; init; }

    public bool OmitShaHeader { get; init; }

    public long? ManifestSize { get; init; }

    public HttpStatusCode DownloadStatus { get; init; } = HttpStatusCode.OK;

    public long? ContentLength { get; init; }

    /// <summary>The manifest carries no signature at all.</summary>
    public bool Unsigned { get; init; }

    /// <summary>The bytes the pipeline signed, when they are not the bytes the server serves.</summary>
    public byte[]? SignedBytes { get; init; }

    /// <summary>The version the signature was made for, when it is not the released one.</summary>
    public string? SignedVersion { get; init; }

    /// <summary>The key that signed, when it is not the one the agent trusts.</summary>
    public AgentReleaseTestKey? SigningKey { get; init; }

    /// <summary>Edits the manifest entry after it was signed (a tampered signature, a swapped file name).</summary>
    public Func<AgentReleaseArchiveDto, AgentReleaseArchiveDto>? Alter { get; init; }
}

/// <summary>The backend as the agent's self-update sees it: <c>agent-release-manifest.json</c> naming release 1.0.1118,
/// signed by the pipeline key, and the archive bytes, both departing from the honest answer as
/// <see cref="ReleaseServing"/> says.</summary>
internal sealed class SignedAgentReleaseHandler(byte[] archive, AgentReleaseTestKey trustedKey, ReleaseServing serving) : HttpMessageHandler
{
    internal const string Version = "1.0.1118";
    internal const string LinuxFileName = "aetheus-agent-linux-x64-v1.0.1118.tar.gz";
    internal const string WindowsFileName = "aetheus-agent-windows-x64-v1.0.1118.zip";
    internal const string Commit = "edf471f794b4aeabdad9a2ffeb6f12e31cf3b38a";

    public static string FileNameOf(string platform) => platform == "windows" ? WindowsFileName : LinuxFileName;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri!.AbsolutePath.EndsWith("/agent-release-manifest.json", StringComparison.Ordinal))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Manifest()) });

        var response = new HttpResponseMessage(serving.DownloadStatus) { Content = new ByteArrayContent(archive) };
        response.Content.Headers.ContentLength = serving.ContentLength ?? archive.LongLength;
        if (!serving.OmitShaHeader)
            response.Headers.TryAddWithoutValidation("X-Content-SHA256", serving.ServedSha ?? DeclaredSha());
        return Task.FromResult(response);
    }

    private string DeclaredSha() => serving.DeclaredSha ?? Convert.ToHexString(SHA256.HashData(archive));

    private AgentReleaseManifestDto Manifest()
    {
        var entry = new AgentReleaseArchiveDto
        {
            Platform = serving.Platform,
            Architecture = "x64",
            FileName = FileNameOf(serving.Platform),
            SizeBytes = serving.ManifestSize ?? archive.LongLength,
            Sha256 = DeclaredSha()
        };
        if (!serving.Unsigned)
        {
            var signed = serving.SignedBytes ?? archive;
            entry = (serving.SigningKey ?? trustedKey).Sign(
                entry, serving.SignedVersion ?? Version, Commit, signed) with
            {
                SizeBytes = entry.SizeBytes,
                Sha256 = entry.Sha256
            };
        }
        if (serving.Alter is not null)
            entry = serving.Alter(entry);

        return new AgentReleaseManifestDto
        {
            SoftwareVersion = Version,
            ProtocolVersion = AgentProtocol.CurrentVersion,
            MinimumSupportedProtocol = AgentProtocol.CurrentVersion - 1,
            MaximumSupportedProtocol = AgentProtocol.MaximumSupportedVersion,
            Commit = Commit,
            Archives = [entry]
        };
    }
}
