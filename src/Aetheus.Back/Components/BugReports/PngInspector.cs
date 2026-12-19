// SPDX-License-Identifier: EUPL-1.2
using System.Buffers.Binary;

namespace Aetheus.Back.Components.BugReports;

/// <summary>
/// Checks that a screenshot is a PNG without decoding it: the 8-byte signature, a first <c>IHDR</c> chunk whose
/// width and height are within the contract's bounds (so a browser asked to draw it cannot be made to allocate a
/// huge bitmap), and the closing <c>IEND</c> chunk (so a truncated upload is refused).
/// </summary>
internal static class PngInspector
{
    /// <summary>Signature (8) plus the whole IHDR chunk: length (4), type (4), data (13), CRC (4).</summary>
    public const int HeaderLength = 33;

    private const int IendLength = 12;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> Ihdr => "IHDR"u8;

    private static ReadOnlySpan<byte> Iend => [0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    /// <summary>Null when the first bytes are a PNG header within bounds, else the reason it is refused.</summary>
    public static string? InspectHeader(ReadOnlySpan<byte> head)
    {
        if (head.Length < HeaderLength || !head[..8].SequenceEqual(Signature))
            return "The screenshot is not a PNG image.";
        if (BinaryPrimitives.ReadUInt32BigEndian(head[8..12]) != 13 || !head[12..16].SequenceEqual(Ihdr))
            return "The screenshot has no valid PNG header.";

        var width = BinaryPrimitives.ReadUInt32BigEndian(head[16..20]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(head[20..24]);
        if (width == 0 || height == 0)
            return "The screenshot has an empty size.";
        if (width > BugReportLimits.MaxScreenshotSide || height > BugReportLimits.MaxScreenshotSide
            || (long)width * height > BugReportLimits.MaxScreenshotPixels)
            return "The screenshot dimensions exceed the allowed maximum.";
        return null;
    }

    /// <summary>Null when the image is a complete PNG within bounds, else the reason it is refused.</summary>
    public static string? Inspect(ReadOnlySpan<byte> png)
    {
        var header = InspectHeader(png);
        if (header is not null)
            return header;
        return png.Length >= HeaderLength + IendLength && png[^IendLength..].SequenceEqual(Iend)
            ? null
            : "The screenshot PNG is truncated.";
    }
}
