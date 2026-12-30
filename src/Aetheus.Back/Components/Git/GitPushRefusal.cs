// SPDX-License-Identifier: EUPL-1.2
using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace Aetheus.Back.Components.Git;

/// <summary>The answer to a push that is too large, in git's own protocol: git throws away the body of an HTTP error
/// answered to a push, so a 413 would show a status and no reason. This one is an HTTP 200 whose report refuses every
/// ref, with the explanation on the side band that git prints as <c>remote:</c> lines.</summary>
internal static class GitPushRefusal
{
    private const byte ReportBand = 1;
    private const byte MessageBand = 2;
    // side-band-64k: a packet holds 65520 bytes, its 4 byte length and its band byte included.
    private const int MaxBandPayload = 65515;

    /// <param name="prelude">The command list of the push, read by
    /// <see cref="GitReceivePackRefParser.ReadCommandPreludeAsync"/>.</param>
    public static MemoryStream Create(byte[] prelude, long maximumBytes)
    {
        var reason = $"push larger than {Size(maximumBytes)}";
        var capabilities = Capabilities(prelude);
        // Without a report git would take the push as accepted: only an HTTP error tells such a client.
        if (!capabilities.Any(capability => capability.StartsWith("report-status", StringComparison.Ordinal)))
            throw new BadHttpRequestException(reason, StatusCodes.Status413PayloadTooLarge);

        using var report = new MemoryStream();
        WritePacket(report, Encoding.UTF8.GetBytes($"unpack {reason}\n"));
        foreach (var command in GitReceivePackRefParser.ParseCommands(prelude))
            WritePacket(report, Encoding.UTF8.GetBytes($"ng {command.Reference} {reason}\n"));
        report.Write("0000"u8);

        var response = new MemoryStream();
        if (!capabilities.Contains("side-band-64k"))
        {
            report.WriteTo(response);
        }
        else
        {
            WriteBand(response, MessageBand, Encoding.UTF8.GetBytes(
                $"This push is larger than {Size(maximumBytes)}, the most this server accepts in one push. "
                + "Nothing was written.\n"
                + "Push the history in several pieces, oldest first:\n"
                + "  git push <remote> <older-commit>:refs/heads/<branch>\n"
                + "then again with a later commit, until the whole branch is sent.\n"));
            WriteBand(response, ReportBand, report.ToArray());
            response.Write("0000"u8);
        }
        response.Position = 0;
        return response;
    }

    private static string Size(long bytes) => bytes % (1024 * 1024) == 0
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024 * 1024)} MiB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes");

    // git writes its capabilities after a NUL in its first command. "shallow <commit>" packets come before it when the
    // push is made from a shallow clone. A packet starts with its length in hexadecimal, on 4 bytes.
    private static string[] Capabilities(byte[] prelude)
    {
        var offset = 0;
        while (offset + 4 <= prelude.Length
            && int.TryParse(Encoding.ASCII.GetString(prelude, offset, 4), NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out var length)
            && length >= 4 && length <= prelude.Length - offset)
        {
            var packet = Encoding.UTF8.GetString(prelude, offset + 4, length - 4);
            var separator = packet.IndexOf('\0', StringComparison.Ordinal);
            if (separator >= 0)
                return packet[(separator + 1)..].TrimEnd('\n').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            offset += length;
        }
        return [];
    }

    private static void WriteBand(Stream destination, byte band, byte[] payload)
    {
        for (var offset = 0; offset < payload.Length; offset += MaxBandPayload)
        {
            var length = Math.Min(MaxBandPayload, payload.Length - offset);
            var framed = new byte[length + 1];
            framed[0] = band;
            payload.AsSpan(offset, length).CopyTo(framed.AsSpan(1));
            WritePacket(destination, framed);
        }
    }

    private static void WritePacket(Stream destination, byte[] payload)
    {
        destination.Write(Encoding.ASCII.GetBytes((payload.Length + 4).ToString("x4", CultureInfo.InvariantCulture)));
        destination.Write(payload);
    }
}
