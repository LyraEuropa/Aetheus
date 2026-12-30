// SPDX-License-Identifier: EUPL-1.2
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Aetheus.Agent.Core.Collectors;

/// <summary>Reduces the process a container starts to a hash: enough to tell two containers of one name apart, without
/// sending a command line that may hold a secret.</summary>
internal static class DockerContainerCommandHash
{
    /// <summary>SHA-256 (lowercase hexadecimal) of the <c>path</c> and <c>args</c> Docker reports, which are the resolved
    /// entrypoint and command; empty when Docker names no process.</summary>
    internal static string Read(JsonElement root)
    {
        var path = DockerInspectJson.String(root, "path");
        if (path.Length == 0) return string.Empty;
        // As a JSON array, so that ["a b"] and ["a", "b"] differ.
        List<string?> process = [path];
        if (root.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
            process.AddRange(args.EnumerateArray().Select(arg => arg.ValueKind == JsonValueKind.String ? arg.GetString() : arg.GetRawText()));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(process))));
    }
}
