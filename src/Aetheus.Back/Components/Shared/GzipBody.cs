// SPDX-License-Identifier: EUPL-1.2
using System.IO.Compression;

namespace Aetheus.Back.Components.Shared;

/// <summary>Reads a body its server sends gzip-compressed whatever the request says (the NuGet registration hive), for the
/// guarded clients, which do not decompress.</summary>
internal static class GzipBody
{
    /// <summary>The body decompressed when it starts with the gzip magic, as received otherwise. Past
    /// <paramref name="maxBytes"/> once decompressed, throws <see cref="InvalidDataException"/>.</summary>
    public static async Task<byte[]> DecompressAsync(byte[] bytes, int maxBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length < 2 || bytes[0] != 0x1F || bytes[1] != 0x8B) return bytes;
        await using var source = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (result.Length + read > maxBytes) throw new InvalidDataException("The decompressed registry answer is too large.");
            result.Write(buffer, 0, read);
        }

        return result.ToArray();
    }
}
